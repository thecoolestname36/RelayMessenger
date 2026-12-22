using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// A text message shown in chat (inbound or outbound). <paramref name="RelayMs"/>: the relay time (Unix ms) it arrived with;
/// ours carry the relay-clock stamp they were sent with (they never come back to us live). Null when unknown.
/// <paramref name="Mode"/>: how a DM travelled (<see cref="DeliveryMode.Direct"/> on <c>web/</c>); a message saved without one is Broadcast.
/// <paramref name="Receipt"/>: what the other person's device said about our DM.
/// <paramref name="ReplyId"/>: the id of the message of the same conversation it answers (Meshtastic's <c>reply_id</c>), 0 for none;
/// with <paramref name="IsReaction"/> it is a reaction to that message and <paramref name="Text"/> is the emoji
/// (docs/reactions-plan.md). A reaction is never drawn as a bubble: it shows under its message.
/// </summary>
public sealed record ChatMessage(
    uint PacketId,
    uint From,
    uint To,
    string FromName,
    string Text,
    string? Channel,
    bool IsDirect,
    bool IsOutgoing,
    DateTime TimestampUtc,
    long? RelayMs = null,
    DeliveryMode Mode = DeliveryMode.Broadcast,
    Receipt Receipt = Receipt.None,
    uint ReplyId = 0,
    bool IsReaction = false)
{
    /// <summary>Their device said that it could not take it: it can be sent again.</summary>
    public bool NotReceived => Receipt.IsRefusal();
}

/// <summary>
/// What the user fills in for a waypoint. <paramref name="Id"/> 0 = a new one. <paramref name="Icon"/> is a Unicode
/// code point (0 = 📍); <paramref name="Locked"/> locks it to our node; <paramref name="ExpiresUtc"/> null = never.
/// </summary>
/// <param name="Channel">The channel a new waypoint goes out on (null: the primary). Edits and deletes always use the channel it was made on.</param>
public sealed record WaypointDraft(uint Id, double Latitude, double Longitude, string Name, string Description, int Icon, bool Locked, DateTime? ExpiresUtc, string? Channel = null);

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
    private static readonly TimeSpan ReplyThrottle = TimeSpan.FromMinutes(5);
    /// <summary>At most one NodeInfo reply per this long across all askers (firmware's <c>allocReply</c> refuses within 30 minutes of any NodeInfo). Announces do not count.</summary>
    private static readonly TimeSpan NodeInfoReplyThrottle = TimeSpan.FromMinutes(30);
    /// <summary>At most one position reply per this long, overall (firmware's <c>allocReply</c> throttle).</summary>
    private static readonly TimeSpan PositionReplyThrottle = TimeSpan.FromMinutes(3);
    /// <summary>A request older than this (by its packet time) is not answered.</summary>
    private static readonly TimeSpan MaxRequestAge = TimeSpan.FromMinutes(5);
    private const int MaxRequestIds = 8;
    /// <summary>At most this many acknowledgments wait to go out, so a burst of direct messages cannot hold up what the user sends.</summary>
    private const int MaxWaitingAcks = 10;
    /// <summary>The same message is acknowledged again only after this long: copies from several gateways arrive closer together, a radio's retries further apart.</summary>
    private static readonly TimeSpan AckAgainAfter = TimeSpan.FromSeconds(5);
    /// <summary>A node that lacks our key is sent our NodeInfo at most this often.</summary>
    private static readonly TimeSpan KeyRepairGap = TimeSpan.FromMinutes(1);
    private readonly Dictionary<uint, DateTime> _keyRepairs = new(); // when we last sent a node our NodeInfo for its missing key (guarded by _gate)
    private readonly Dictionary<(uint From, uint Id), DateTime> _acked = new(); // when we last acknowledged a message (guarded by _gate)

    /// <summary>A pause this long between packets means the browser had its turn, so a new slice starts.</summary>
    private static readonly TimeSpan IdleReset = TimeSpan.FromMilliseconds(16);

    /// <summary>One queued delivery; it is acknowledged (<see cref="MeshDelivery.MarkHandledAsync"/>) once handled.</summary>
    private readonly record struct Inbound(MeshDelivery Delivery)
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
    private readonly HashSet<uint> _pendingIds = new();               // our messages not yet handed to the relay (saved as pending)

    private readonly object _inboxGate = new();
    private readonly Queue<Inbound> _inbox = new();
    private bool _pumping;
    private long _sliceStart;   // Stopwatch timestamp: start of the current run of work without yielding
    private long _lastWorkEnd;  // Stopwatch timestamp: when the last packet was handled

    private readonly object _gate = new();

    /// <summary>
    /// A kept message and its arrival number. Radios stamp whole seconds, so messages of one second are ordered by relay
    /// time: history streams newest first and the saved copy loads in no particular order, so arrival order would show them
    /// the wrong way round (and drop older ones between the bubbles being read). Arrival decides only when both are equal.
    /// </summary>
    private readonly record struct Entry(ChatMessage Message, long Seq) : IComparable<Entry>
    {
        private (long Ticks, long RelayMs, long Seq) Key => (Message.TimestampUtc.Ticks,
            Message.RelayMs ?? (Message.TimestampUtc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond, Seq);

        public int CompareTo(Entry other) => Key.CompareTo(other.Key);
    }

    /// <summary>
    /// The messages, one list per conversation (<see cref="MessageTombstones.ConversationId(ChatMessage)"/>), each sorted by
    /// <see cref="Entry"/>'s order (time, relay time, arrival) so an insert is a binary search and a trim cuts the front.
    /// </summary>
    private readonly Dictionary<string, List<Entry>> _threads = new(StringComparer.Ordinal);
    private long _entrySeq;
    private ChatMessage[]? _snapshot; // all messages in time order, rebuilt when a list changed (null = stale)
    private readonly Dictionary<string, ChatMessage[]> _threadSnapshots = new(StringComparer.Ordinal); // the same, per conversation
    private readonly HashSet<(uint From, uint Id)> _messageKeys = new(); // chat dedupe, independent of the bounded _seen window
    private readonly HashSet<(uint, uint)> _seen = new();
    private readonly Queue<(uint, uint)> _seenOrder = new();
    private readonly Dictionary<uint, DateTime> _lastReplyTo = new();
    private DateTime? _lastPositionReply;
    private DateTime? _lastNodeInfoReply;
    private readonly OwnLocation? _ownLocation;

    /// <summary>Our position requests, per node (guarded by <c>_gate</c>): the state shown in the node details and the packet ids that may be answered.</summary>
    private sealed class PendingRequest(PositionRequestStatus status, DateTime sentUtc, List<uint> ids)
    {
        public PositionRequestStatus Status { get; set; } = status;
        public DateTime SentUtc { get; } = sentUtc;
        public List<uint> Ids { get; } = ids;
    }
    private readonly Dictionary<uint, PendingRequest> _requests = new();
    private Task? _startTask;
    private DateTime _lastNodeInfoUtc = DateTime.MinValue;

    // The channels' signing keys, made once: every channel text is signed (docs/no-server-keys-plan.md §2.4).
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
        ChannelKeyring? keyring = null)
    {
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

        _mqtt.RawMessageReceived += OnRawMessage;
        _mqtt.WebMessageReceived += OnWebMessage;
        _mqtt.OnConnectionStatusChanged += OnMqttConnection;
        _outbound.OnChanged += OnOutboundChanged;
        _outbound.OnSent += OnOutboundSent;
        // Recorded channels, per-channel positions and waypoints are keyed by channel name: they follow a rename.
        _channels.OnChannelRenamed += _nodes.RenameChannel;
    }

    /// <summary>Raised when the state of a position request changes (sent, answered, no response, no reply yet).</summary>
    public event Action? OnPositionRequestChanged;

    /// <summary>How long a position request waits for an answer before it reads "No reply yet".</summary>
    internal TimeSpan NoReplyDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The clock for the reply throttles (position and NodeInfo), the NodeInfo announce timing and the age of our requests (tests move it).</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>While we take part and are connected, our NodeInfo is announced again after this long without one (firmware: every 3 hours).</summary>
    internal TimeSpan NodeInfoBroadcastInterval { get; set; } = TimeSpan.FromHours(3);

    /// <summary>A page load announces only when the last announce (saved across loads) is at least this old.</summary>
    internal TimeSpan StartAnnounceGap { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How often the periodic announce checks whether it is due (tests shorten it).</summary>
    internal TimeSpan NodeInfoCheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Raised when an outgoing packet is queued or handed to the relay.</summary>
    public event Action? OnSendQueueChanged;

    /// <summary>True while one of our outgoing messages is still waiting to be handed to the relay.</summary>
    public bool IsQueued(ChatMessage message) => message.IsOutgoing && _outbound.IsQueued(message.PacketId);

    /// <summary>True for an outgoing message that was given up: the relay never confirmed it (see <see cref="OutboundQueue"/>).</summary>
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

    public bool IsStarted { get; private set; }

    public IReadOnlyList<ChatMessage> Messages
    {
        get { lock (_gate) { return _snapshot ??= BuildSnapshotLocked(); } }
    }

    /// <summary>
    /// One conversation's messages, oldest first. Costs nothing while it has not changed, and never depends on how many
    /// messages the other conversations hold: use it, not a filter over <see cref="Messages"/>, for anything that runs
    /// while history streams in.
    /// </summary>
    public IReadOnlyList<ChatMessage> MessagesIn(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var id = MessageTombstones.ConversationId(key);
        lock (_gate)
        {
            if (_threadSnapshots.TryGetValue(id, out var cached)) return cached;
            if (!_threads.TryGetValue(id, out var list)) return [];
            var copy = new ChatMessage[list.Count];
            for (var i = 0; i < copy.Length; i++) copy[i] = list[i].Message;
            return _threadSnapshots[id] = copy;
        }
    }

    /// <summary>The nodes we have direct messages with.</summary>
    public IReadOnlyList<uint> DirectPeers()
    {
        // A thread of reactions only is no conversation (HasShownLocked).
        lock (_gate) { return _threads.Values.Where(l => l.Count > 0 && l[0].Message.IsDirect && HasShownLocked(l)).Select(l => l[0].Message.IsOutgoing ? l[0].Message.To : l[0].Message.From).ToList(); }
    }

    /// <summary>A conversation's list changed (null: any of them). Call under <c>_gate</c>.</summary>
    private void StaleLocked(string? conversationId)
    {
        _snapshot = null;
        if (conversationId is null) _threadSnapshots.Clear(); else _threadSnapshots.Remove(conversationId);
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

    private async Task StartCoreAsync(CancellationToken ct)
    {
        try
        {
            await _identity.GetAsync(ct).ConfigureAwait(false);
            // The last announce, from before this page load: the start announce and the 3-hour timer count from it.
            if (await _identity.GetLastAnnouncedAsync().ConfigureAwait(false) is { } last && last <= Clock()) _lastNodeInfoUtc = last;
            await _channels.EnsureLoadedAsync().ConfigureAwait(false);
            // The saved node database first: keys and removal times must be known before any packet is handled.
            await _nodes.LoadAsync().ConfigureAwait(false);
            await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
            // The messages kept on this device, before anything is handled: threads, previews and unread counts are back at once.
            await RestoreMessagesAsync().ConfigureAwait(false);
            await RestoreHeldAsync().ConfigureAwait(false);
        }
        finally { _restored.TrySetResult(); }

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

        IsStarted = true;

        try
        {
            // A reload soon after an announce stays quiet (a real node announces on boot, not on every page load).
            if (Clock() - _lastNodeInfoUtc >= StartAnnounceGap)
                await AnnounceIfParticipatingAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Initial NODEINFO announce failed");
        }

        _ = PeriodicAnnounceLoopAsync();
    }

    /// <summary>Announces our NodeInfo whenever <see cref="NodeInfoBroadcastInterval"/> has passed since the last one (any announce resets the wait). Never throws.</summary>
    private async Task PeriodicAnnounceLoopAsync()
    {
        while (true)
        {
            try
            {
                var tick = NodeInfoCheckInterval < NodeInfoBroadcastInterval ? NodeInfoCheckInterval : NodeInfoBroadcastInterval;
                await Task.Delay(tick).ConfigureAwait(false);
                if (_mqtt.IsConnected && Clock() - _lastNodeInfoUtc >= NodeInfoBroadcastInterval)
                    await AnnounceIfParticipatingAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Periodic NODEINFO announce failed");
                try { await Task.Delay(NodeInfoCheckInterval).ConfigureAwait(false); } catch { }
            }
        }
    }

    public DecodedMeshPacket? Decode(byte[] payload)
        => MeshPacketCodec.TryDecode(payload, _channels.Channels, _identity.Current, _nodes.GetSenderKey);

    // ---- Inbound ----

    /// <summary>
    /// A live packet (<c>msh/</c> or <c>web/</c>, never a replayed one) that carries a relay time was handled, in arrival
    /// order. History sync counts it as heard only now: a packet that arrived but was not handled must still be paged.
    /// </summary>
    public event Action<DateTime>? LiveHandled;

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
                if (!item.Delivery.Replayed && item.Delivery.RelayTime is { } relayTime) LiveHandled?.Invoke(relayTime);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to handle MQTT message on {Topic}", item.Topic);
            }
            finally
            {
                // Handled, dropped or failed: the relay may send the next streamed packet. Never awaited here (it may
                // be a network call); a failure is only logged.
                _ = AcknowledgeAsync(item.Delivery);
            }
            _lastWorkEnd = Stopwatch.GetTimestamp();
        }
    }

    private Task ProcessAsync(Inbound item)
        => item.Topic.StartsWith(WebTopic.Prefix, StringComparison.Ordinal)
            ? HandleWebAsync(item.Topic, item.Delivery.Payload, item.Delivery.RelayTime, item.Delivery.Replayed)
            : HandleRawAsync(item.Topic, item.Delivery.Payload, item.Delivery.RelayTime, item.Delivery.Replayed, item.Delivery.RelaySource, item.Delivery.RelayKey);

    /// <summary>
    /// A stored packet from Relay Services (a history page): handled exactly like a live one through the same queue, but as
    /// replayed: the same dedupe, never acknowledged, never put on the air, answered only on <c>web/</c>. Completes once handled.
    /// </summary>
    public Task HandleReplayedAsync(string topic, byte[] payload, DateTime? relayTimeUtc)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new Inbound(new MeshDelivery(topic, payload, relayTimeUtc, true, null, () => { done.TrySetResult(); return ValueTask.CompletedTask; })));
        return done.Task;
    }

    private async Task AcknowledgeAsync(MeshDelivery delivery)
    {
        if (delivery.Handled is null) return;
        try
        {
            await delivery.MarkHandledAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not acknowledge the message on {Topic}", delivery.Topic);
        }
    }

    private async Task HandleRawAsync(string topic, byte[] payload, DateTime? relayTimeUtc = null, bool replayed = false,
        string? relaySource = null, byte[]? relayKey = null)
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
            if (decoded.Data?.Portnum == PortNum.TextMessageApp) await HandleOwnTextAsync(decoded, me, replayed).ConfigureAwait(false);
            // Our waypoints come back the same way after a reload (history), so they stay on the map.
            else if (decoded.Data?.Portnum == PortNum.WaypointApp) HandleOwnWaypoint(decoded);
            return;
        }
        if (!MarkSeen(packet.From, packet.Id))
        {
            // A radio that missed our acknowledgment sends its message again: answer again, as the firmware does for a repeat
            // straight from the sender (NextHopRouter::shouldFilterReceived), not for a copy that was relayed.
            // The same for a routing packet that asks for an acknowledgment (an answer repeated by a radio that missed ours).
            if (!replayed && packet.HopStart > 0 && packet.HopStart == packet.HopLimit &&
                (decoded.Data?.Portnum == PortNum.RoutingApp || (decoded.Data?.Portnum == PortNum.TextMessageApp && !IsIgnoredText(packet.From, packet.Id))))
                await AnswerWantAckAsync(decoded, me).ConfigureAwait(false);
            return;
        }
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
        var webProven = !replayed && relaySource == RelayProperties.SourceWebProven && relayKey is not null;
        // Their web app showed itself on this packet, readable or not: the relay checked its from. History never counts.
        if (decoded.Data is null)
        {
            if (webProven) _nodes.NoteLiveWebProven(packet.From, relayKey!, RelayMsOf(relayTimeUtc) ?? RelayNowMs);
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
                // An ignored direct text is not acknowledged: the radio is told nothing about a Direct conversation.
                if (await HandleTextAsync(decoded, me, replayed, relaySource, relayKey).ConfigureAwait(false) && !replayed)
                    await AnswerWantAckAsync(decoded, me).ConfigureAwait(false);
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
                HandleWaypoint(decoded);
                break;
            case PortNum.TelemetryApp:
                HandleTelemetry(decoded);
                break;
        }
        // (it may be the NodeInfo that brought the key)
        if (webProven)
            _nodes.NoteLiveWebProven(packet.From, relayKey, RelayMsOf(relayTimeUtc) ?? RelayNowMs);
    }

    /// <summary>A DM held for its sender's key; <paramref name="Seq"/> is the holding order (oldest = lowest).</summary>
    private readonly record struct HeldDm(long Seq, uint Id, string Topic, byte[] Payload, DateTime? RelayTime, bool Replayed);

    /// <summary>Held DMs to us, waiting for their sender's key, per sender and oldest first (bounded by <see cref="MaxHeldForKey"/> unless streaming).</summary>
    private readonly Dictionary<uint, List<HeldDm>> _heldForKey = new();
    private int _heldCount;
    private long _heldSeq;
    private bool _streaming;
    private bool _heldDirty; // changed since they were last saved
    private const int MaxHeldForKey = 64;

    /// <summary>localStorage key of the held DMs, still encrypted (JSON).</summary>
    internal const string HeldKey = "mesh_held_dms";

    /// <summary>A held DM as saved: its topic, the raw envelope and its relay time (Unix ms).</summary>
    private sealed record SavedHeld(string Topic, byte[] Payload, long? RelayMs);

    /// <summary>
    /// Saves the held DMs when they changed. <c>HistorySync</c> calls it before each save of its holes: those have moved past
    /// a held DM, so a reload that forgot it would never get it again. Throws when the storage does.
    /// </summary>
    public async Task SaveHeldAsync()
    {
        if (_storage is null) return;
        SavedHeld[] held;
        lock (_gate)
        {
            if (!_heldDirty) return;
            _heldDirty = false;
            held = _heldForKey.Values.SelectMany(l => l).OrderBy(h => h.Seq).Select(h => new SavedHeld(h.Topic, h.Payload, RelayMsOf(h.RelayTime))).ToArray();
        }
        try { await _storage.SetItemAsync(HeldKey, JsonSerializer.Serialize(held)).ConfigureAwait(false); }
        catch { lock (_gate) { _heldDirty = true; } throw; }
    }

    /// <summary>
    /// Takes up the DMs held when the page closed, as history (nothing in them is answered). One whose key arrived since is
    /// shown; the others wait on.
    /// </summary>
    private async Task RestoreHeldAsync()
    {
        if (_storage is null) return;
        SavedHeld[]? saved = null;
        try { if (await _storage.GetItemAsync(HeldKey).ConfigureAwait(false) is { Length: > 0 } json) saved = JsonSerializer.Deserialize<SavedHeld[]>(json); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "The saved held messages could not be read"); }
        if (saved is not { Length: > 0 }) return;
        lock (_gate) { _streaming = true; } // no cap until the history sync says whether more is to come
        foreach (var h in saved)
        {
            if (h is not { Topic: not null, Payload: not null }) continue;
            try { await HandleRawAsync(h.Topic, h.Payload, h.RelayMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null, replayed: true).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "A saved held message could not be handled"); }
        }
        lock (_gate) { _heldDirty = true; }
    }

    /// <summary>
    /// Tells the router history is still to come (a stream runs, or was interrupted). While it is, DMs held for a sender's key are never dropped (newest
    /// first, a DM usually arrives before its sender's older NodeInfo); when all has arrived, the cap of
    /// <see cref="MaxHeldForKey"/> applies again and the oldest held DMs beyond it are dropped.
    /// </summary>
    public void SetStreaming(bool streaming)
    {
        lock (_gate)
        {
            _streaming = streaming;
            if (!streaming) while (_heldCount > MaxHeldForKey) DropOldestHeldLocked();
        }
        // History comes newest first, so a real conversation looks like a request until our own older text arrives.
        if (!streaming)
        {
            EnforceRequestCaps(null);
            ReleaseHeldReactions(null); // a key may have come by other means meanwhile (a NodeInfo)
        }
    }

    /// <summary>Drops the oldest held DM (lowest holding number). Call under <c>_gate</c>.</summary>
    private void DropOldestHeldLocked()
    {
        uint oldestFrom = 0;
        var oldest = long.MaxValue;
        foreach (var (from, list) in _heldForKey)
            if (list[0].Seq < oldest) { oldest = list[0].Seq; oldestFrom = from; }
        var l = _heldForKey[oldestFrom];
        l.RemoveAt(0);
        if (l.Count == 0) _heldForKey.Remove(oldestFrom);
        _heldCount--;
        _heldDirty = true;
    }

    /// <inheritdoc />
    public bool IsWaitingForNodeInfo(uint peerNode)
    {
        lock (_gate) { return _heldForKey.ContainsKey(peerNode); }
    }

    /// <inheritdoc />
    public event Action? Changed;

    // A sender's node info has been asked for (guarded by _gate): once per sender.
    private readonly HashSet<uint> _askedNodeInfo = new();

    /// <summary>Asks <paramref name="from"/> for its node info (a new live packet), once per sender; a request that could not go out (no channel known, not connected) is tried again later.</summary>
    private async Task AskNodeInfoOnceAsync(uint from)
    {
        lock (_gate) { if (!_askedNodeInfo.Add(from)) return; }
        try { await RequestUserInfoAsync(from).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_gate) { _askedNodeInfo.Remove(from); }
            _logger.LogDebug(ex, "Could not ask {Node} for its node info yet", from);
        }
    }

    private void OnMqttConnection(bool connected)
    {
        if (!connected) return;
        uint[] waiting;
        lock (_gate) { waiting = _heldForKey.Keys.ToArray(); }
        foreach (var from in waiting) _ = AskNodeInfoOnceAsync(from);
    }

    private void HoldForKey(uint from, uint id, string topic, byte[] payload, DateTime? relayTimeUtc, bool replayed)
    {
        var added = false;
        lock (_gate)
        {
            _seen.Remove((from, id)); // not handled yet: its retry must not count as a duplicate
            if (!_heldForKey.TryGetValue(from, out var list)) _heldForKey[from] = list = new List<HeldDm>();
            if (list.Exists(h => h.Id == id)) return; // another gateway's copy, or one the stream brought again
            list.Add(new HeldDm(_heldSeq++, id, topic, payload, relayTimeUtc, replayed));
            _heldCount++;
            _heldDirty = true;
            added = true;
            if (!_streaming) while (_heldCount > MaxHeldForKey) DropOldestHeldLocked();
        }
        if (!added) return;
        Changed?.Invoke();
        _ = AskNodeInfoOnceAsync(from); // the thread says "Waiting for their node info"; the answer arrives live
    }

    /// <summary>Decodes the DMs held for <paramref name="from"/> now that its key is known.</summary>
    private async Task RetryHeldForKeyAsync(uint from)
    {
        List<HeldDm> ready;
        lock (_gate)
        {
            if (!_heldForKey.Remove(from, out var list)) return;
            ready = list;
            _heldCount -= ready.Count;
            _heldDirty = true;
        }
        Changed?.Invoke();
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
        if (!pos.HasLatitudeI || !pos.HasLongitudeI) return false;
        var lat = pos.LatitudeI / 1e7;
        var lon = pos.LongitudeI / 1e7;
        if (lat == 0 && lon == 0) return false;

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
    /// "Enable Position Requests" on, with a fix from this page load, at most once per <see cref="PositionReplyThrottle"/>.
    /// Anything else is silent (never a "no response" error). The reply goes to the asker on the channel the request came in on,
    /// at that channel's precision, carries the request's packet id and is channel-encrypted (never PKI).
    /// </summary>
    private async Task AnswerPositionRequestAsync(DecodedMeshPacket decoded, MeshIdentity me)
    {
        if (ArrivalChannel(decoded) is not { } name) return;
        if (_channels.Find(name) is not { PositionRequests: true } config) return;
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
        await EnsureParticipatingAsync(default).ConfigureAwait(false);
        var data = MeshPacketCodec.PositionData(fix.Latitude, fix.Longitude, fix.Altitude is { } alt ? (int)Math.Round(alt) : null,
            DateTimeOffset.UtcNow, bits, requestId: decoded.Packet.Id);
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, data, decoded.Packet.From);
        _outbound.Enqueue(publish, OutboundKind.PositionReply);
    }

    /// <summary>
    /// Acknowledges a live packet to us whose sender asked for it (<c>want_ack</c>), as a radio does
    /// (<c>ReliableRouter::sniffReceived</c>): without it the sender's radio transmits the packet again and again and reports
    /// it as undelivered. That is a direct message, or a radio's answer to one of ours (its acknowledgment or error asks too).
    /// It goes back the way the packet came: sealed to the sender for a PKI packet (the firmware's own form when the two share
    /// no channel), else on the packet's channel. Once, and again when the sender repeats the packet.
    /// An answer is acknowledged only when it came straight from its sender (hop limit 0, so it reaches no further) and
    /// without asking in turn.
    /// <para>
    /// RADIO SAFETY: never for history or an old packet (callers pass only live ones, and the age is checked here), and one
    /// that cannot go out in time is dropped: by then the sender's radio has long stopped waiting, and it would only cost airtime.
    /// </para>
    /// </summary>
    private async Task AnswerWantAckAsync(DecodedMeshPacket decoded, MeshIdentity? me)
    {
        var packet = decoded.Packet;
        if (me is null || !packet.WantAck || packet.To != me.NodeNum || IsStaleRequest(decoded)) return;
        var answer = decoded.Data?.Portnum == PortNum.RoutingApp;
        if (answer && (packet.HopStart == 0 || packet.HopStart != packet.HopLimit)) return;
        if (!await _identity.IsParticipatingAsync().ConfigureAwait(false)) return;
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
            if (ArrivalChannel(decoded) is not { } name) return;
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
    /// A routing packet to us. An error or acknowledgment for one of our direct texts (matched by its request id, and only
    /// when it comes from the node the text went to) marks the text, live or from history alike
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
            switch (routing.ErrorReason)
            {
                case Routing.Types.Error.NoResponse:
                    ClearNoResponse(packet.From, requestId);
                    break;
                case Routing.Types.Error.None:
                    MarkReceipts(packet.From, [requestId], Receipt.Delivered, DeliveryMode.Broadcast);
                    break;
                case Routing.Types.Error.PkiUnknownPubkey:
                    var repair = !replayed && !IsStaleRequest(decoded) && AwaitsConfirmation(packet.From, requestId);
                    MarkReceipts(packet.From, [requestId], Receipt.NeedsKey, DeliveryMode.Broadcast);
                    if (repair) await SendNodeInfoForMissingKeyAsync(decoded, me).ConfigureAwait(false);
                    break;
                case Routing.Types.Error.NoChannel:
                    MarkReceipts(packet.From, [requestId], Receipt.Unreadable, DeliveryMode.Broadcast);
                    break;
            }
        }
        if (!replayed) await AnswerWantAckAsync(decoded, me).ConfigureAwait(false);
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

    /// <summary>True when <paramref name="id"/> is a Broadcast text of ours to <paramref name="peer"/> that is not confirmed yet.</summary>
    private bool AwaitsConfirmation(uint peer, uint id)
    {
        lock (_gate)
        {
            return _threads.TryGetValue($"d:{peer}", out var thread)
                && thread.Any(e => e.Message is { IsOutgoing: true, Mode: DeliveryMode.Broadcast } m && m.PacketId == id && m.Receipt != Receipt.Delivered);
        }
    }

    /// <summary>
    /// Our NodeInfo to a node whose radio said that it lacks our key, as the radio itself sends its own then, on the channel the
    /// answer came in on (none for a sealed answer: then nothing goes), at most once per <see cref="KeyRepairGap"/> per node.
    /// Nothing is sent again: the user taps Resend. The caller has checked that the answer is live and recent.
    /// </summary>
    private async Task SendNodeInfoForMissingKeyAsync(DecodedMeshPacket decoded, MeshIdentity me)
    {
        if (ArrivalChannel(decoded) is not { } name) return;
        var to = decoded.Packet.From;
        if (!await _identity.IsParticipatingAsync().ConfigureAwait(false)) return;
        var now = Clock();
        lock (_gate)
        {
            if (_keyRepairs.TryGetValue(to, out var last) && now - last < KeyRepairGap) return;
            _keyRepairs[to] = now;
        }
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, ResolveChannel(name), MeshPacketCodec.NodeInfoData(me), to);
        _outbound.Enqueue(publish, OutboundKind.NodeInfoReply, slot: to); // one per node: a reply to another node never takes its place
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
    private static bool IsStaleRequest(DecodedMeshPacket decoded) => DateTime.UtcNow - PacketTime(decoded) > MaxRequestAge;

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
            user.Role.ToString()), decoded.RelayTimeUtc, ArrivalChannel(decoded));
        if (_nodes.GetSenderKey(packet.From) is not null) await RetryHeldForKeyAsync(packet.From).ConfigureAwait(false);

        // Never answer a request that is history delivered to us (relay-replay flag): it was answered long ago.
        var stale = replayed || IsStaleRequest(decoded);
        if (!stale && decoded.Data.WantResponse && me is not null &&
            (packet.To == me.NodeNum || packet.To == MeshPacketCodec.BroadcastAddress))
        {
            // Nothing is consumed before we take part: a request that met silence may be asked again.
            if (!await _identity.IsParticipatingAsync().ConfigureAwait(false)) return;
            // As firmware does (broadcast and to-us requests alike): the reply goes to the asker on the channel the request
            // came in on, which is how a radio learns the channel that reaches us. A request with no channel (a direct
            // message) is answered with our usual broadcast announce on the primary channel.
            var channel = ArrivalChannel(decoded) is { } name ? _channels.Channels.FirstOrDefault(c => c.Name == name) : null;
            var now = Clock();
            lock (_gate)
            {
                if (_lastReplyTo.TryGetValue(packet.From, out var last) && now - last < ReplyThrottle) return;
                if (channel is not null)
                {
                    if (_lastNodeInfoReply is { } lastReply && now - lastReply < NodeInfoReplyThrottle) return;
                    _lastNodeInfoReply = now;
                }
                _lastReplyTo[packet.From] = now;
            }
            if (channel is not null)
                await ReplyNodeInfoAsync(packet.From, channel, packet.Id).ConfigureAwait(false);
            else
                await AnnounceIfParticipatingAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Our NodeInfo to one node, on <paramref name="channel"/>, answering its request (<paramref name="requestId"/>); the caller has checked that we take part.</summary>
    private async Task ReplyNodeInfoAsync(uint to, MeshChannel channel, uint requestId)
    {
        var me = await _identity.GetAsync().ConfigureAwait(false);
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.NodeInfoData(me, false, requestId), to);
        _outbound.Enqueue(publish, OutboundKind.NodeInfoReply, slot: to);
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
            if (_messageKeys.Add((msg.From, msg.PacketId)))
            {
                InsertLocked(msg);
                if (pending) _pendingIds.Add(msg.PacketId);
                trimmed = TrimLocked(msg);
            }
            // The same message can arrive twice (live echo, replay overlap after a long gap): keep one. A relay copy of
            // our message that still waits for its confirmation, was given up, or came back as failed after a reload, shows
            // that it did arrive.
            else if (msg.IsOutgoing && (_unsent.Remove((msg.From, msg.PacketId)) | _outbound.MarkArrived(msg.PacketId)))
            {
                _unsentSealed.Remove((msg.From, msg.PacketId));
                _pendingIds.Remove(msg.PacketId);
                delivered = FindLocked(msg.From, msg.PacketId, MessageTombstones.ConversationId(msg));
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

    /// <summary>
    /// Adds the message to its conversation's list, in <see cref="Entry"/>'s order (history and live traffic can
    /// interleave). A binary search, so older messages arriving last (newest-first streams) stay cheap.
    /// Call under <c>_gate</c>.
    /// </summary>
    private void InsertLocked(ChatMessage msg)
    {
        var id = MessageTombstones.ConversationId(msg);
        if (!_threads.TryGetValue(id, out var list)) _threads[id] = list = new List<Entry>();
        var entry = new Entry(msg, _entrySeq++);
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (list[mid].CompareTo(entry) < 0) lo = mid + 1; else hi = mid;
        }
        list.Insert(lo, entry);
        StaleLocked(id);
    }

    private ChatMessage? FindLocked(uint from, uint packetId, string conversationId)
        => _threads.TryGetValue(conversationId, out var list)
            ? list.Find(e => e.Message.From == from && e.Message.PacketId == packetId).Message
            : null;

    /// <summary>Drops the oldest messages of <paramref name="msg"/>'s conversation beyond the cap. Call under <c>_gate</c>.</summary>
    private List<ChatMessage> TrimLocked(ChatMessage msg)
    {
        if (!_threads.TryGetValue(MessageTombstones.ConversationId(msg), out var list) || list.Count <= InMemoryCap) return [];
        var cut = list.Count - InMemoryCap;
        var removed = new List<ChatMessage>(cut);
        for (var i = 0; i < cut; i++)
        {
            removed.Add(list[i].Message);
            ForgetKeysLocked(list[i].Message);
        }
        list.RemoveRange(0, cut);
        StaleLocked(MessageTombstones.ConversationId(msg));
        return removed;
    }

    /// <summary>Every message in <see cref="Entry"/>'s order: a merge of the sorted per-conversation lists. Call under <c>_gate</c>.</summary>
    private ChatMessage[] BuildSnapshotLocked()
    {
        var total = 0;
        foreach (var l in _threads.Values) total += l.Count;
        var all = new ChatMessage[total];
        var lists = _threads.Values.ToArray();
        if (lists.Length == 1)
        {
            for (var i = 0; i < total; i++) all[i] = lists[0][i].Message;
            return all;
        }
        var next = new int[lists.Length];
        var heap = new PriorityQueue<int, Entry>(lists.Length);
        for (var k = 0; k < lists.Length; k++)
            if (lists[k].Count > 0) heap.Enqueue(k, lists[k][0]);
        for (var n = 0; heap.TryDequeue(out var k, out _); n++)
        {
            all[n] = lists[k][next[k]].Message;
            if (++next[k] < lists[k].Count) heap.Enqueue(k, lists[k][next[k]]);
        }
        return all;
    }

    private async Task RestoreMessagesAsync()
    {
        if (_archive is null) return;
        var snapshot = await _archive.LoadAsync().ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var m in snapshot.Messages)
            {
                if (!_messageKeys.Add((m.From, m.PacketId))) continue;
                InsertLocked(m);
            }
            foreach (var k in snapshot.Unsent) _unsent.Add((k.From, k.Id));
            foreach (var (k, packet) in snapshot.Sealed) _unsentSealed[(k.From, k.Id)] = packet;
        }
        if (snapshot.Messages.Count > 0) OnMessagesChanged?.Invoke();
    }

    /// <summary>
    /// A sent message stops being "pending" in the saved copy once it left the queue (handed to the relay); one given up
    /// stays pending, so it also comes back as not sent.
    /// </summary>
    private void OnOutboundChanged()
    {
        if (_archive is not null)
        {
            uint[] ids;
            lock (_gate) { ids = _pendingIds.ToArray(); }
            var done = ids.Where(id => !_outbound.IsQueued(id) && !_outbound.IsFailed(id)).ToList();
            if (done.Count > 0)
            {
                List<ChatMessage> sent;
                lock (_gate)
                {
                    foreach (var id in done) _pendingIds.Remove(id);
                    var doneIds = done.ToHashSet();
                    sent = _threads.Values.SelectMany(l => l).Select(e => e.Message).Where(m => m.IsOutgoing && doneIds.Contains(m.PacketId)).ToList();
                }
                foreach (var m in sent) _archive.Save(m, false);
            }
        }
        OnSendQueueChanged?.Invoke();
    }

    /// <summary>Deletes the chat held for a channel (by name). Returns how many messages were removed.</summary>
    public int RemoveChannelMessages(string channelName)
    {
        ArgumentNullException.ThrowIfNull(channelName);
        return RemoveMessages(m => !m.IsDirect && m.Channel == channelName).Count;
    }

    /// <summary>Removes the messages <paramref name="match"/> picks, here and from this device's saved copy. Returns them.</summary>
    public IReadOnlyList<ChatMessage> RemoveMessages(Func<ChatMessage, bool> match)
    {
        ArgumentNullException.ThrowIfNull(match);
        var gone = new List<Entry>();
        lock (_gate)
        {
            foreach (var (id, list) in _threads.ToArray())
            {
                var kept = new List<Entry>(list.Count);
                var before = gone.Count;
                foreach (var e in list) { if (match(e.Message)) gone.Add(e); else kept.Add(e); }
                if (gone.Count == before) continue;
                if (kept.Count == 0) _threads.Remove(id);
                else { list.Clear(); list.AddRange(kept); }
            }
            foreach (var e in gone) ForgetKeysLocked(e.Message);
            if (gone.Count > 0) StaleLocked(null);
        }
        // Newest first, as the single list was walked from its end.
        gone.Sort((a, b) => b.CompareTo(a));
        var removed = gone.Select(e => e.Message).ToList();
        if (removed.Count == 0) return removed;
        _archive?.Remove(removed);
        OnMessagesChanged?.Invoke();
        return removed;
    }

    /// <summary>A removed message is forgotten by the dedupe, unsent and pending sets. Call under <c>_gate</c>.</summary>
    private void ForgetKeysLocked(ChatMessage m)
    {
        _messageKeys.Remove((m.From, m.PacketId));
        _unsent.Remove((m.From, m.PacketId));
        _unsentSealed.Remove((m.From, m.PacketId));
        _sharedPositions.Remove((m.From, m.PacketId));
        if (m.IsOutgoing) _pendingIds.Remove(m.PacketId);
    }

    // ---- Outbound ----

    /// <summary>
    /// Shows the text in its channel and queues it (see <see cref="OutboundQueue"/>): this returns once it is queued,
    /// not when it is sent. <see cref="IsQueued"/> tells whether it is still waiting. <paramref name="replyId"/>: the id of the
    /// channel's message it answers (Meshtastic's <c>reply_id</c>), 0 for none.
    /// </summary>
    public async Task SendTextAsync(string text, string? channelName = null, uint replyId = 0, CancellationToken ct = default)
    {
        ValidateText(text);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var channel = ResolveChannel(channelName);
        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);

        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.TextData(text, replyId), signText: SigningKeyOf(channel));
        // Shown first, then queued: the bubble is marked pending until the packet is handed to the relay.
        var stamp = RelayNowUtc;
        AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, MeshPacketCodec.BroadcastAddress, me.LongName, text,
            channel.Name, false, true, stamp, RelayMsOf(stamp), ReplyId: replyId), pending: true);
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    /// <summary>
    /// Sends a DM in the DM's mode (<see cref="DeliveryModeService.ModeOf"/>): Direct on <c>web/</c> (no NodeInfo first, nothing
    /// reaches the mesh, up to <see cref="WebMessage.MaxTextBytes"/>), else Broadcast as a PKI packet (<see cref="MaxTextBytes"/>).
    /// Throws <see cref="ArgumentException"/> for a text over the mode's limit (<see cref="TextLimit"/>). <paramref name="replyId"/>:
    /// the id of the DM's message it answers, 0 for none (in either mode, as Meshtastic's <c>reply_id</c>).
    /// </summary>
    public async Task SendDirectTextAsync(uint to, string text, uint replyId = 0, CancellationToken ct = default)
    {
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        // The user writing to a request makes it a DM.
        if (_delivery.IsWaiting(to)) await ApproveRequestAsync(to).ConfigureAwait(false);
        var mode = _delivery.ModeOf(to);
        ValidateText(text, mode);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var key = PeerKey(to);

        if (mode == DeliveryMode.Direct)
        {
            var id = MeshCrypto.NewPacketId();
            var web = BuildWebText(me, to, key, text, id, replyId);
            var at = RelayNowUtc;
            AddMessage(new ChatMessage(id, me.NodeNum, to, me.LongName, text, null, true, true, at, RelayMsOf(at), DeliveryMode.Direct, ReplyId: replyId), pending: true, sealedPacket: web.Payload);
            _outbound.EnqueueWeb(web, OutboundKind.WebText);
            return;
        }

        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        var publish = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, to, key, MeshPacketCodec.TextData(text, replyId), wantAck: true, text: true);
        var stamp = RelayNowUtc;
        AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, to, me.LongName, text, null, true, true, stamp, RelayMsOf(stamp), ReplyId: replyId), pending: true, sealedPacket: publish.Payload);
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    /// <summary>
    /// Shares our location with <paramref name="peer"/> in the DM's mode (docs/location-share-plan.md), as <see cref="SendDirectTextAsync"/>
    /// decides it (writing to a request approves it). <paramref name="precise"/>: the exact fix (32 bits), else rounded to the
    /// approximate precision (<see cref="LocationShare.ApproximateBits"/>). Broadcast: a PKI position (no ack, no response, as
    /// <see cref="OutboundKind.PositionShare"/>), then a PKI text that asks for an acknowledgment. Direct: one sealed text with the
    /// position inside. Our text shows at once, pending. The position is kept for this visit, so a resend can carry it, and
    /// recorded on our own node (a DM position), so the share's tap shows us what the other person got. Nothing on a channel, and nothing of location sharing, our own pin or the
    /// channel broadcast is touched. Throws <see cref="InvalidOperationException"/> when no key is known for the peer.
    /// </summary>
    public async Task SendLocationAsync(uint peer, GeoPosition fix, bool precise, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fix);
        ValidatePoint(fix.Latitude, fix.Longitude);
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        if (_delivery.IsWaiting(peer)) await ApproveRequestAsync(peer).ConfigureAwait(false);
        var mode = _delivery.ModeOf(peer);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var text = LocationShare.Text(me.NodeNum);
        ValidateText(text, mode);
        var key = PeerKey(peer);
        var bits = precise ? PositionPrecision.Precise : LocationShare.ApproximateBits(_channels.BroadcastChannel);

        // Rounded as PositionData rounds, so both modes give the same point. Kept for this visit: a resend that goes Direct carries it.
        var sentAt = DateTimeOffset.UtcNow;
        var pos = Position.Parser.ParseFrom(MeshPacketCodec.PositionData(fix.Latitude, fix.Longitude, null, null, bits).Payload);
        var shared = new WebPosition(pos.LatitudeI, pos.LongitudeI, bits, sentAt.ToUnixTimeSeconds());
        // Our own node's page shows what we shared, as theirs shows it for us: our own packets are never read back, so it is
        // recorded here. It is a DM position of our own node; the map draws our pin from the browser's fix only.
        _nodes.UpdateDmPosition(PositionNode(me.NodeNum, pos.LatitudeI, pos.LongitudeI, 0, bits, shared.Time, sentAt.UtcDateTime) with { Name = me.LongName, GatewayId = me.UserId });

        if (mode == DeliveryMode.Direct)
        {
            var id = MeshCrypto.NewPacketId();
            var web = BuildWebText(me, peer, key, text, id, 0, shared);
            lock (_gate) { _sharedPositions[(me.NodeNum, id)] = shared; }
            var at = RelayNowUtc;
            AddMessage(new ChatMessage(id, me.NodeNum, peer, me.LongName, text, null, true, true, at, RelayMsOf(at), DeliveryMode.Direct), pending: true, sealedPacket: web.Payload);
            _outbound.EnqueueWeb(web, OutboundKind.WebText);
            return;
        }

        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        var position = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, peer, key,
            MeshPacketCodec.PositionData(fix.Latitude, fix.Longitude, null, sentAt, bits), wantAck: false);
        _outbound.Enqueue(position, OutboundKind.PositionShare, slot: peer);
        var publish = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, peer, key, MeshPacketCodec.TextData(text), wantAck: true, text: true);
        lock (_gate) { _sharedPositions[(me.NodeNum, publish.Packet.Id)] = shared; }
        var stamp = RelayNowUtc;
        AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, peer, me.LongName, text, null, true, true, stamp, RelayMsOf(stamp)), pending: true, sealedPacket: publish.Payload);
        _outbound.Enqueue(publish, OutboundKind.Text);
    }

    /// <summary>
    /// Reacts to <paramref name="target"/> with <paramref name="emoji"/>, as the Meshtastic apps do (docs/reactions-plan.md): a text
    /// with the emoji flag and the target's id, on its channel, or to the DM peer in the DM's mode (Direct: a sealed <c>react</c> on
    /// <c>web/</c>; Broadcast: a PKI packet that asks for an acknowledgment). It shows at once and is queued as a text is
    /// (<see cref="IsQueued"/>, <see cref="IsFailed"/>, and after a reload "not sent" when it never went out). The same emoji again
    /// (<see cref="MessageReactions.KeyOf"/>) sends our reaction again when it was given up; otherwise false, sending nothing, as
    /// while the same one is being sent or the DM is a request that waits. Throws <see cref="ArgumentException"/> for what is not
    /// one emoji, or a target that is a reaction; <see cref="InvalidOperationException"/> when no key is known for the peer,
    /// <see cref="ArgumentException"/> when the channel was removed.
    /// </summary>
    public async Task<bool> SendReactionAsync(ChatMessage target, string emoji, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.IsReaction) throw new ArgumentException("A reaction cannot be reacted to.", nameof(target));
        if (!MessageReactions.IsEmoji(emoji)) throw new ArgumentException("A reaction is one emoji.", nameof(emoji));
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        // Looked up and reserved at once: a second tap while this one still waits (storage, our names first) sends nothing.
        var reserved = (MessageTombstones.ConversationId(target), target.PacketId, MessageReactions.KeyOf(emoji));
        ChatMessage? ours;
        lock (_gate)
        {
            ours = _threads.TryGetValue(reserved.Item1, out var thread)
                ? thread.Find(e => e.Message.IsReaction && e.Message.From == me.NodeNum && e.Message.ReplyId == target.PacketId && MessageReactions.KeyOf(e.Message.Text) == reserved.Item3).Message
                : null;
            if (ours is not null && !IsFailed(ours)) return false;
            if (!_reacting.Add(reserved)) return false;
        }
        try
        {
            return ours is not null ? await ResendAsync(ours, ct).ConfigureAwait(false) : await ReactAsync(me, target, emoji, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) { _reacting.Remove(reserved); }
        }
    }

    private async Task<bool> ReactAsync(MeshIdentity me, ChatMessage target, string emoji, CancellationToken ct)
    {
        if (!target.IsDirect)
        {
            var channel = ResolveChannel(target.Channel);
            await EnsureParticipatingAsync(ct).ConfigureAwait(false);
            await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);
            var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.TextData(emoji, target.PacketId, emoji: true));
            var stamp = RelayNowUtc;
            AddMessage(new ChatMessage(publish.Packet.Id, me.NodeNum, MeshPacketCodec.BroadcastAddress, me.LongName, emoji, channel.Name, false, true, stamp, RelayMsOf(stamp),
                ReplyId: target.PacketId, IsReaction: true), pending: true);
            _outbound.Enqueue(publish, OutboundKind.Text);
            return true;
        }

        var peer = target.IsOutgoing ? target.To : target.From;
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        if (_delivery.IsWaiting(peer)) return false; // a request is answered first
        var key = PeerKey(peer);
        if (_delivery.ModeOf(peer) == DeliveryMode.Direct)
        {
            var web = BuildWebReaction(me, key, target.PacketId, emoji, MeshCrypto.NewPacketId());
            var at = RelayNowUtc;
            AddMessage(new ChatMessage(web.Id, me.NodeNum, peer, me.LongName, emoji, null, true, true, at, RelayMsOf(at), DeliveryMode.Direct,
                ReplyId: target.PacketId, IsReaction: true), pending: true, sealedPacket: web.Payload);
            _outbound.EnqueueWeb(web, OutboundKind.WebText);
            return true;
        }

        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        var pki = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, peer, key, MeshPacketCodec.TextData(emoji, target.PacketId, emoji: true), wantAck: true);
        var sent = RelayNowUtc;
        AddMessage(new ChatMessage(pki.Packet.Id, me.NodeNum, peer, me.LongName, emoji, null, true, true, sent, RelayMsOf(sent),
            ReplyId: target.PacketId, IsReaction: true), pending: true, sealedPacket: pki.Payload);
        _outbound.Enqueue(pki, OutboundKind.Text);
        return true;
    }

    /// <summary>
    /// Sends a text or a reaction of ours again that was given up (<see cref="IsFailed"/>) or that the other device could not take
    /// (<see cref="ChatMessage.NotReceived"/>), as the Meshtastic app's Resend does: the same bubble (same place, same time), back
    /// in the queue. While the DM is still in the message's mode and the relay may have it all the same (it was not confirmed, or
    /// the page closed first) it is the same bytes again, so the relay can drop a repeat and nobody sees it twice. Otherwise it
    /// is a new message in the DM's current mode: a new id, and the old id is tombstoned and its copy removed, so history cannot
    /// bring the dropped one back. A packet the relay refused gets a new id as well. A location share that goes Direct carries its
    /// position again (<see cref="SharedPositionOf"/>); as Broadcast it is the text alone.
    /// False when there is nothing to resend (not given up, no longer held). Throws
    /// <see cref="InvalidOperationException"/> when it can no longer be built: no key known for the DM peer, or its
    /// channel was removed (<see cref="ArgumentException"/>), or the text is too long for the DM's mode.
    /// </summary>
    public async Task<bool> ResendAsync(ChatMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var failed = IsFailed(message);
        if (!failed && !message.NotReceived) return false;
        await _delivery.EnsureLoadedAsync().ConfigureAwait(false);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var mode = message.IsDirect ? _delivery.ModeOf(message.To) : DeliveryMode.Broadcast;
        if (!message.IsDirect) await AnnounceNamesOnAsync(ResolveChannel(message.Channel), me).ConfigureAwait(false); // throws when it was removed
        var refused = failed && _outbound.IsFailed(message.PacketId) && _outbound.Unconfirmed(message.PacketId) is null && _outbound.UnconfirmedWeb(message.PacketId) is null;
        if (failed && !refused && mode == message.Mode && me.NodeNum == message.From) return Again(message, me);

        ValidateText(message.Text, mode);
        MeshPublish? publish = null;
        WebPublish? web = null;
        uint newId;
        if (message.IsDirect && mode == DeliveryMode.Direct)
        {
            newId = MeshCrypto.NewPacketId();
            web = BuildWebFor(me, message, PeerKey(message.To), newId);
        }
        else
        {
            var data = DataFor(message);
            publish = message.IsDirect
                ? MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, message.To, PeerKey(message.To), data, wantAck: true, text: !message.IsReaction)
                : BuildChannelFor(me, ResolveChannel(message.Channel), data, message.IsReaction);
            newId = publish.Packet.Id;
        }
        ChatMessage now;
        lock (_gate)
        {
            if (!_threads.TryGetValue(MessageTombstones.ConversationId(message), out var thread)) return false;
            var i = thread.FindIndex(e => e.Message.From == message.From && e.Message.PacketId == message.PacketId);
            if (i < 0) return false;
            _messageKeys.Remove((message.From, message.PacketId));
            _unsent.Remove((message.From, message.PacketId));
            _unsentSealed.Remove((message.From, message.PacketId));
            _pendingIds.Remove(message.PacketId);
            // A share's position follows it to the new id: it may be given up, and sent again, once more.
            if (_sharedPositions.Remove((message.From, message.PacketId), out var shared)) _sharedPositions[(message.From, newId)] = shared;
            var resent = thread[i].Message with { PacketId = newId, Mode = mode, Receipt = Receipt.None };
            thread[i] = thread[i] with { Message = resent };
            StaleLocked(MessageTombstones.ConversationId(message));
            _messageKeys.Add((message.From, newId));
            _pendingIds.Add(resent.PacketId);
            now = resent;
        }
        if (message.IsDirect) _archive?.Tombstones.AddMessages([(message.From, message.PacketId)]);
        _archive?.Remove([message]);
        _archive?.Save(now, true, sealedPacket: web?.Payload ?? (now.IsDirect ? publish!.Payload : null));
        _outbound.ForgetFailed(message.PacketId);
        if (web is not null) _outbound.EnqueueWeb(web, OutboundKind.WebText);
        else _outbound.Enqueue(publish!, OutboundKind.Text); // raises OnSendQueueChanged: the bubble shows queued again
        return true;
    }

    /// <summary>
    /// Queues the same packet again. A channel packet is built anew, byte for byte the same. Sealing a direct message is random, so
    /// its own bytes are used, unless they are gone or the recipient has a new key and could not read them.
    /// </summary>
    private bool Again(ChatMessage message, MeshIdentity me)
    {
        MeshPublish? publish = null;
        WebPublish? web = null;
        byte[]? resealed = null;
        if (message.IsDirect)
        {
            var key = PeerKey(message.To);
            byte[]? sent;
            lock (_gate) { _unsentSealed.TryGetValue((message.From, message.PacketId), out sent); }
            if (message.Mode == DeliveryMode.Direct)
            {
                var topic = WebTopic.Build(message.IsReaction ? WebTopic.React : WebTopic.Text, key, me.PublicKey);
                sent = _outbound.UnconfirmedWeb(message.PacketId)?.Payload ?? sent;
                if (sent is not null && WebMessage.Open(me.PrivateKey, topic, sent) is not null) web = new WebPublish(topic.Topic, sent, message.PacketId);
                else resealed = (web = BuildWebFor(me, message, key, message.PacketId)).Payload;
            }
            else
            {
                var data = DataFor(message);
                sent = _outbound.Unconfirmed(message.PacketId)?.Payload ?? sent;
                if (sent is not null && MeshPacketCodec.TryDecode(sent, [], me, _ => key) is { Data: not null } readable)
                    publish = new MeshPublish(MeshPacketCodec.EnvelopeTopic(_mqtt.Region, MeshPacketCodec.PkiChannelId, me.NodeNum), sent, readable.Packet,
                        MeshPacketCodec.PkiHeaders(key, text: !message.IsReaction)); // the same headers: the packet id, the sender and the recipient did not change
                else
                    resealed = (publish = MeshPacketCodec.BuildPkiPacket(_mqtt.Region, me, message.To, key, data, message.PacketId, wantAck: true, text: !message.IsReaction)).Payload;
            }
        }
        else publish = BuildChannelFor(me, ResolveChannel(message.Channel), DataFor(message), message.IsReaction, message.PacketId);
        ChatMessage? held;
        lock (_gate)
        {
            held = FindLocked(message.From, message.PacketId, MessageTombstones.ConversationId(message));
            if (held is null) return false;
            _unsent.Remove((message.From, message.PacketId));
            _unsentSealed.Remove((message.From, message.PacketId));
            _pendingIds.Add(message.PacketId);
        }
        if (resealed is not null) _archive?.Save(held, true, sealedPacket: resealed);
        _outbound.ForgetFailed(message.PacketId);
        if (web is not null) _outbound.EnqueueWeb(web, OutboundKind.WebText);
        else _outbound.Enqueue(publish!, OutboundKind.Text);
        return true;
    }

    /// <summary>Our own identity once it is loaded (null before): for what names our own node.</summary>
    public MeshIdentity? Me => _identity.Current;

    /// <summary>The channel's signing key, or null for a keyless channel: its texts carry no header.</summary>
    private ChannelSigningKey? SigningKeyOf(MeshChannel channel) => _keyring.KeyOf(channel.Name, channel.Key);

    // A text of ours that is sent again (the same packet id, so the same signature) or built anew; a reaction carries no header.
    private MeshPublish BuildChannelFor(MeshIdentity me, MeshChannel channel, Data data, bool reaction, uint? packetId = null)
        => MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, data, packetId: packetId, signText: reaction ? null : SigningKeyOf(channel));

    private byte[] PeerKey(uint node) => _nodes.GetPublicKey(node)
        ?? throw new InvalidOperationException($"No public key known for {MeshPacketCodec.FormatNodeId(node)}; wait for its NODEINFO");

    /// <summary>
    /// Sends our position on the channel that carries it (<see cref="ChannelService.BroadcastChannel"/>), rounded to that
    /// channel's precision as Meshtastic firmware does, and shows it on our map. Returns false, sending nothing, when no
    /// channel shares our position.
    /// </summary>
    public async Task<bool> SendPositionAsync(double latitude, double longitude, int? altitudeMeters = null, CancellationToken ct = default)
    {
        ValidatePoint(latitude, longitude);

        if (_channels.BroadcastChannel is not { } config) return false;
        var channel = ResolveChannel(config.Name);
        var bits = PositionPrecision.WireBits(config);
        if (bits <= 0) return false;

        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        await AnnounceNamesOnAsync(channel, me).ConfigureAwait(false);

        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel,
            MeshPacketCodec.PositionData(latitude, longitude, altitudeMeters, now, bits));
        lock (_gate) { _positionSending = (publish.Packet.Id, PositionKey(config, me), latitude, longitude, bits); }
        _outbound.Enqueue(publish, OutboundKind.Position);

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

    /// <summary>
    /// Announces our NodeInfo only once this browser takes part in the mesh (see <see cref="MeshIdentityService.IsParticipatingAsync"/>):
    /// a browser that has not sent anything yet stays silent, also towards other nodes asking for it.
    /// </summary>
    public async Task AnnounceIfParticipatingAsync(CancellationToken ct = default)
    {
        if (!await _identity.IsParticipatingAsync().ConfigureAwait(false)) return;
        await SendNodeInfoAsync(false, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Called by every send the user makes (text, DM, position, waypoint): the first one announces our NodeInfo, queued
    /// ahead of it, so the others learn our name and key (needed for DMs) as we start to take part.
    /// </summary>
    private async Task EnsureParticipatingAsync(CancellationToken ct)
    {
        if (await _identity.MarkParticipatingAsync().ConfigureAwait(false)) await SendNodeInfoAsync(false, ct).ConfigureAwait(false);
    }

    public async Task SendNodeInfoAsync(bool wantResponse = false, CancellationToken ct = default)
    {
        await _identity.MarkParticipatingAsync().ConfigureAwait(false);
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        var channel = ResolveChannel(null);

        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.NodeInfoData(me, wantResponse));
        await ClaimNamesAsync(channel, me, publish.Packet.Id, always: true).ConfigureAwait(false);
        _outbound.Enqueue(publish, OutboundKind.NodeInfo);
        _lastNodeInfoUtc = Clock(); // saved only once the relay has it (OnOutboundSent): a reload before that announces again
    }

    private void OnOutboundSent(OutboundKind kind, uint packetId)
    {
        if (kind == OutboundKind.NodeInfo) _ = _identity.SetLastAnnouncedAsync(Clock()); // never throws
        if (kind is OutboundKind.NodeInfo or OutboundKind.ChannelNodeInfo) ConfirmNames(packetId);
        if (kind == OutboundKind.Position)
        {
            (uint Id, string Key, double Latitude, double Longitude, int Bits)? sent;
            lock (_gate) { sent = _positionSending; }
            if (sent is { } p && p.Id == packetId) OnPositionConfirmed?.Invoke(p.Key, p.Latitude, p.Longitude, p.Bits);
        }
    }

    // The latest broadcast position handed to the queue: a newer one replaces one still waiting, so only the latest counts.
    private (uint Id, string Key, double Latitude, double Longitude, int Bits)? _positionSending;

    /// <summary>The relay has our broadcast position: the channel's <see cref="PositionKeyAsync"/>, where, and the precision it went out at.</summary>
    public event Action<string, double, double, int>? OnPositionConfirmed;

    /// <summary>What a broadcast on this channel is remembered by: our node and the channel (name and key, hashed).</summary>
    public async Task<string> PositionKeyAsync(ChannelConfig config) => PositionKey(config, await _identity.GetAsync().ConfigureAwait(false));

    private static string PositionKey(ChannelConfig config, MeshIdentity me)
        => $"{MeshPacketCodec.FormatNodeId(me.NodeNum)}:{ChannelId(MeshChannel.FromBase64(config.Name, config.Psk))}";

    // The names announced on each channel, by channel id: confirmed by the relay (saved), and the latest packet on its way in
    // this page load. Only the latest counts: the queue replaces a waiting one, and an older one already in flight lands
    // before it. A reload loses the queue, so only the confirmed ones count then.
    private Task<Dictionary<string, ChannelNames>>? _namesRead;
    private readonly Dictionary<string, (uint PacketId, string Names)> _namesSending = new();

    /// <summary>
    /// Our announce goes out on the primary channel only (as a radio's), so whoever talks with us on another one, or was away and
    /// reads it from stored history, would keep our old names. So the first text, position or waypoint on a channel since they
    /// changed, or since the relay restarted (its history is in memory only), is preceded by a NodeInfo there. A channel we only
    /// read never gets one.
    /// </summary>
    private async Task AnnounceNamesOnAsync(MeshChannel channel, MeshIdentity me)
    {
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel, MeshPacketCodec.NodeInfoData(me));
        if (await ClaimNamesAsync(channel, me, publish.Packet.Id).ConfigureAwait(false))
            _outbound.Enqueue(publish, OutboundKind.ChannelNodeInfo, unchecked((uint)ChannelId(channel).GetHashCode()));
    }

    /// <summary>Notes that <paramref name="packetId"/> carries our names to a channel. False (nothing noted, unless <paramref name="always"/>) when this relay already has them there, or they are on their way.</summary>
    private async Task<bool> ClaimNamesAsync(MeshChannel channel, MeshIdentity me, uint packetId, bool always = false)
    {
        Task<Dictionary<string, ChannelNames>> read;
        lock (_gate) { read = _namesRead ??= _identity.GetChannelNamesAsync(); }
        var confirmed = await read.ConfigureAwait(false);
        var id = ChannelId(channel);
        var names = $"{MeshPacketCodec.FormatNodeId(me.NodeNum)}|{me.ShortName}|{me.LongName}";
        var epoch = _services?.EpochMs; // History's start from Relay Services; null (Services off or unreachable): only the names count
        lock (_gate)
        {
            if (!always)
            {
                if (_namesSending.TryGetValue(id, out var latest)) { if (latest.Names == names) return false; }
                else if (confirmed.TryGetValue(id, out var known) && known?.Names == names && (epoch is null || known.Epoch == epoch)) return false;
            }
            _namesSending[id] = (packetId, names);
            return true;
        }
    }

    private void ConfirmNames(uint packetId)
    {
        Dictionary<string, ChannelNames> save;
        var current = _channels.Channels.Select(ChannelId).ToHashSet();
        lock (_gate)
        {
            // An older packet of the channel (already in flight when a newer one was claimed) changes nothing: the newer one lands after it.
            var channel = _namesSending.FirstOrDefault(e => e.Value.PacketId == packetId).Key;
            if (channel is null || _namesRead is not { IsCompletedSuccessfully: true } read) return;
            _namesSending.Remove(channel, out var sent);
            // The relay that just acknowledged the packet is the one that holds it.
            read.Result[channel] = new ChannelNames(sent.Names, _services?.EpochMs);
            foreach (var gone in read.Result.Keys.Where(k => !current.Contains(k)).ToList()) read.Result.Remove(gone);
            save = new(read.Result);
        }
        _ = _identity.SetChannelNamesAsync(save); // never throws
    }

    /// <summary>A channel as others see it, name and key, without storing the key a second time.</summary>
    private static string ChannelId(MeshChannel c)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([.. Encoding.UTF8.GetBytes(c.Name), 0, .. c.Key]).AsSpan(0, 8));

    /// <summary>
    /// Android's "Request user info": sends our NodeInfo straight to <paramref name="to"/>, asking it to answer with its own
    /// (<c>want_response</c>), so a removed node's current key arrives live at once. It goes on the node's recorded channel
    /// (see <see cref="NodeService.GetRecordedChannel"/>), with no fallback to another one: when there is none, it was
    /// removed, or the relay is not connected, nothing is sent and this throws <see cref="InvalidOperationException"/> with
    /// the same words as a position request (<see cref="PositionRequestText"/>).
    /// Queued like any publish (paced). It is a separate kind from our broadcast announce, so neither replaces the other.
    /// </summary>
    public async Task RequestUserInfoAsync(uint to, CancellationToken ct = default)
    {
        var me = await _identity.GetAsync(ct).ConfigureAwait(false);
        if (to == me.NodeNum || to == MeshPacketCodec.BroadcastAddress || to < 4)
            throw new ArgumentException("Pick another node.", nameof(to));
        if (RequestChannel(to, out var channel) is { } failure) throw new InvalidOperationException(PositionRequestText.Message(failure));
        await _identity.MarkParticipatingAsync().ConfigureAwait(false);
        var publish = MeshPacketCodec.BuildChannelPacket(_mqtt.Region, me, channel!, MeshPacketCodec.NodeInfoData(me, wantResponse: true), to);
        _outbound.Enqueue(publish, OutboundKind.NodeInfoRequest, to);
    }

    /// <summary>Why a request to <paramref name="node"/> cannot go out (null when it can): no channel known, the channel was removed, or no relay connection.</summary>
    private PositionRequestStatus? RequestChannel(uint node, out MeshChannel? channel)
    {
        channel = null;
        if (_nodes.GetRecordedChannel(node) is not { } name) return new PositionRequestStatus(PositionRequestState.NotHeardOnChannel);
        channel = _channels.Channels.FirstOrDefault(c => c.Name == name);
        if (channel is null) return new PositionRequestStatus(PositionRequestState.ChannelRemoved, name);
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
    /// only the time. Announces us first when we have not yet (a request counts as taking part). Returns where the request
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

        await EnsureParticipatingAsync(ct).ConfigureAwait(false);
        (double, double, int?)? position = null;
        var bits = PositionPrecision.Precise;
        if (_ownLocation?.Current is { } fix && _channels.Find(channel!.Name) is { SharesPosition: true } config)
        {
            position = (fix.Latitude, fix.Longitude, fix.Altitude is { } alt ? (int)Math.Round(alt) : null);
            bits = PositionPrecision.WireBits(config);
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
    public DateTime RelayNowUtc => Clock() + _mqtt.RelayClockOffset;

    private MeshChannel ResolveChannel(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return _channels.Primary ?? throw new InvalidOperationException("No channel configured.");
        return _channels.Channels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
            ?? throw new ArgumentException($"Unknown channel '{name}'.", nameof(name));
    }

    /// <summary>The longest text, in UTF-8 bytes, that goes out in <paramref name="mode"/>: 200 as Broadcast (a radio may carry it), 2,000 as Direct.</summary>
    public static int TextLimit(DeliveryMode mode) => mode == DeliveryMode.Direct ? WebMessage.MaxTextBytes : MaxTextBytes;

    private static void ValidateText(string text, DeliveryMode mode = DeliveryMode.Broadcast)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (Encoding.UTF8.GetByteCount(text) > TextLimit(mode))
            throw new ArgumentException($"Text exceeds {TextLimit(mode)} bytes.", nameof(text));
    }
}
