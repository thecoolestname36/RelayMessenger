using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// What an outbound packet is, for pacing: a newer packet of the same kind (and slot) replaces one still waiting. Each kind
/// below is its own slot, so a broadcast or a reply never replaces a queued request and the other way round.
/// </summary>
public enum OutboundKind
{
    Text,
    Position,
    /// <summary>Our NodeInfo to everybody on a channel (ahead of the first thing we send there, or an announce); its slot is the channel.</summary>
    NodeInfo,
    /// <summary>A position request to one node; its slot is the node, so a second request to it replaces the first.</summary>
    PositionRequest,
    /// <summary>
    /// Our NodeInfo to one node (the answer to its request, or for its missing key), not the one to everybody, which is
    /// <see cref="NodeInfo"/>; its slot is the node, so one to another node never replaces it.
    /// </summary>
    NodeInfoReply,
    /// <summary>
    /// The answer to a position request, sent to the asker (not our broadcast, which is <see cref="Position"/>), so neither
    /// replaces the other. At most one waits at a time: a request that comes in while one waits is ignored (reply throttle).
    /// </summary>
    PositionReply,
    /// <summary>
    /// The PKI position of a location share to one peer (not a channel broadcast, which is <see cref="Position"/>, so neither
    /// replaces the other); its slot is the peer, so a second share to the same peer replaces the first while it waits. Given up
    /// silently like every position: the share's text carries the failure.
    /// </summary>
    PositionShare,
    /// <summary>A waypoint made, changed or deleted; its slot is the waypoint, so only its latest state goes out.</summary>
    Waypoint,
    /// <summary>A request for one node's user info; its slot is the node.</summary>
    NodeInfoRequest,
    /// <summary>Our acknowledgment of a direct message; its slot is the message, so each has its own.</summary>
    Ack,
    /// <summary>A Direct text or reaction on <c>web/</c>, in the lane of its own; given up as failed like <see cref="Text"/>.</summary>
    WebText,
    /// <summary>A <c>nodeinfo</c> on <c>web/</c> (an announce in a channel, a question who somebody is, or its answer): it waits behind texts and goes silently when given up.</summary>
    WebNodeInfo,
    /// <summary>Our position to a Direct channel: silent when given up, and taken back (<see cref="OutboundQueue.Drop"/>) when location is switched off.</summary>
    WebPosition,
    /// <summary>An <c>ack</c> on <c>web/</c>: the app's own answer, last in its lane and silent when given up.</summary>
    WebAck,
}

/// <summary>A message for the <c>web/</c> lane: its topic, the sealed bytes and the message id (kept so a retry sends the same bytes).</summary>
public sealed record WebPublish(string Topic, byte[] Payload, uint Id);

/// <summary>
/// Paces everything this client publishes to the relay: at most one publish per <see cref="Interval"/> (the shared
/// <see cref="RelayProtocol.ClientSendInterval"/>, 1 s, or longer if the relay asks for it in its CONNACK), first in,
/// first out. The relay disconnects a web client that goes over its own (looser) limit, so this keeps us well inside it.
/// <para>
/// Packets are built (and encrypted) when queued; this only decides when they go out. A packet stays queued until the
/// relay has confirmed it. When it does not, the same bytes go again on a new connection (the relay passes on only one copy),
/// as a radio repeats a packet: <see cref="MaxTries"/> tries within <see cref="GiveUpAfter"/>, then it is given up and only
/// the user sends it again. Our NodeInfo and waypoints are not given up for that (others would never learn the state our own map
/// and settings show): they let the packets behind them go first and try again. While the relay is unreachable, packets not tried yet wait and go out, still in order, once it is back. A position or NodeInfo still waiting is replaced by a newer
/// one (only the latest matters). Queued packets live in memory: a reload loses them.
/// </para>
/// <para>
/// <c>web/</c> messages (Direct, to a person or in a channel) have a lane of their own, paced by the <c>web/</c> budget: the two lanes run side by side and
/// neither waits for the other's pacing, tries or failures. Both share one send loop. In the <c>web/</c> lane a text goes before
/// everything else, so the app's own answers never hold up what the user wrote. Without a proven key (<see cref="WebDmStatus.Unproven"/>)
/// a text there is given up at once as failed and the rest is dropped; while not connected all of it waits.
/// </para>
/// <para>
/// A packet is given up (and reported by <see cref="IsFailed"/>, so its bubble shows "Failed to deliver to relay") when it can never
/// go out: the relay rejects it as invalid (<see cref="ArgumentException"/>), or it fails <see cref="MaxConnectedFailures"/>
/// times while we are connected (the relay refuses it), or it stayed unconfirmed (above). So is one whose Broadcast was refused
/// (<see cref="BroadcastRefusedException"/>), of any kind and at once; <see cref="OnGivenUp"/> says why, and the router sends a text Direct
/// instead. This queue never moves anything from one lane to the other.
/// </para>
/// </summary>
public sealed class OutboundQueue : IDisposable
{
    private static readonly TimeSpan ReconnectPoll = TimeSpan.FromSeconds(5);

    /// <summary>Wait before retrying a send that failed while connected.</summary>
    internal TimeSpan ConnectedRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Failed sends in a row, while connected, after which a packet is given up.</summary>
    public const int MaxConnectedFailures = 5;

    /// <summary>The wall clock, for packets that are worth sending only for a while.</summary>
    internal Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>How often a packet is sent without a confirmation before it is given up (firmware: <c>NUM_RELIABLE_RETX</c>).</summary>
    public const int MaxTries = 3;

    /// <summary>How long after its first try a packet may still go out, reconnecting included; a radio's three tries take about as long.</summary>
    internal TimeSpan GiveUpAfter { get; set; } = TimeSpan.FromSeconds(30);

    private sealed class Item(MeshPublish? mesh, WebPublish? web, OutboundKind kind, uint? slot, DateTime? expiresUtc)
    {
        public DateTime? ExpiresUtc { get; } = expiresUtc;
        public MeshPublish? Mesh { get; set; } = mesh;
        public WebPublish? Web { get; set; } = web;
        public string Topic => Mesh?.Topic ?? Web!.Topic;
        public byte[] Payload => Mesh?.Payload ?? Web!.Payload;
        /// <summary>The packet id of a mesh packet, the message id of a <c>web/</c> one.</summary>
        public uint Id => Mesh?.Packet.Id ?? Web!.Id;
        public OutboundKind Kind { get; } = kind;
        public uint? Slot { get; } = slot;
        public int ConnectedFailures { get; set; }
        /// <summary>When it first went out without being confirmed; null while it never did.</summary>
        public DateTime? FirstTryUtc { get; set; }
        public int Tries { get; set; }
        /// <summary>The relay sent us our own copy of it: it has it, whatever becomes of this send.</summary>
        public bool Arrived { get; set; }
        /// <summary>The latest state of something, not an event: it never gets too old to send, a newer one replaces it.</summary>
        public bool IsState => Kind is OutboundKind.NodeInfo or OutboundKind.Waypoint;
        /// <summary>A newer mesh packet of the same kind and slot replaces it while it waits (texts and <c>web/</c> messages never).</summary>
        public bool Replaceable => Mesh is not null && Kind != OutboundKind.Text;
        /// <summary>Failed and reported to the user when given up; the others go silently.</summary>
        public bool ReportsFailure => Kind is OutboundKind.Text or OutboundKind.WebText;
        /// <summary>Never sent and never failed: nothing about it has reached the relay.</summary>
        public bool Untried => FirstTryUtc is null && Tries == 0 && ConnectedFailures == 0;
    }

    /// <summary>One line of packets with its own pacing and its own turn; <c>msh/</c> and <c>web/</c> each have one.</summary>
    private sealed class Lane(bool web)
    {
        public bool Web { get; } = web;
        public LinkedList<Item> Queue { get; } = new();
        public Item? InFlight { get; set; }
        public bool Running { get; set; }
        public long? LastSentTicks { get; set; }
        /// <summary>Texts given up, by id; with the packet when the relay may have it all the same (it was never confirmed).</summary>
        public Dictionary<uint, object?> Failed { get; } = new();
    }

    private readonly IMqttService _mqtt;
    private readonly ILogger _logger;
    private readonly TimeSpan _baseInterval;
    private readonly object _gate = new();
    private readonly Lane _mesh = new(false);
    private readonly Lane _web = new(true);
    private readonly CancellationTokenSource _disposeCts = new();
    private TaskCompletionSource? _connected;

    private IEnumerable<Lane> Lanes => [_mesh, _web];

    /// <param name="interval">Minimum time between publishes; defaults to <see cref="RelayProtocol.ClientSendInterval"/> (tests pass zero).</param>
    public OutboundQueue(IMqttService mqtt, ILogger<OutboundQueue>? logger = null, TimeSpan? interval = null)
    {
        _mqtt = mqtt ?? throw new ArgumentNullException(nameof(mqtt));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _baseInterval = interval ?? RelayProtocol.ClientSendInterval;
        _mqtt.OnConnectionStatusChanged += OnConnection;
    }

    /// <summary>Raised when a packet is queued or leaves the queue (the UI shows queued messages as pending).</summary>
    public event Action? OnChanged;

    /// <summary>Never throws: a failing subscriber must not end the send loop of a lane.</summary>
    private void RaiseChanged()
    {
        try { OnChanged?.Invoke(); }
        catch (Exception ex) { _logger.LogWarning(ex, "An OnChanged handler failed"); }
    }

    /// <summary>Raised after the relay confirmed a packet, with its kind (the header's location pin pulses on positions) and packet id.</summary>
    public event Action<OutboundKind, uint>? OnSent;

    /// <summary>
    /// Raised after a packet was given up, with its kind, its id and why Broadcast was refused (<see cref="BroadcastRefusal.None"/> for any
    /// other reason, and where an earlier try of it may have gone out all the same). A text counts as failed already (<see cref="IsFailed"/>).
    /// </summary>
    public event Action<OutboundKind, uint, BroadcastRefusal>? OnGivenUp;

    /// <summary>The time kept between publishes: ours, or the relay's if it asks for more.</summary>
    public TimeSpan Interval => _mqtt.MinPublishInterval > _baseInterval ? _mqtt.MinPublishInterval : _baseInterval;

    /// <summary>The time kept between <c>web/</c> publishes: ours, or the relay's <c>web/</c> budget if it asks for more.</summary>
    public TimeSpan WebInterval => _mqtt.MinWebPublishInterval > _baseInterval ? _mqtt.MinWebPublishInterval : _baseInterval;

    private TimeSpan IntervalOf(Lane lane) => lane.Web ? WebInterval : Interval;

    /// <summary>Messages waiting in both lanes (including the ones being sent).</summary>
    public int Count { get { lock (_gate) { return Lanes.Sum(l => l.Queue.Count + (l.InFlight is null ? 0 : 1)); } } }

    /// <summary>How many packets of this kind are waiting.</summary>
    public int CountOf(OutboundKind kind)
    {
        lock (_gate) { return Lanes.Sum(l => l.Queue.Count(i => i.Kind == kind) + (l.InFlight?.Kind == kind ? 1 : 0)); }
    }

    /// <summary>True while the relay has not confirmed the packet (or <c>web/</c> message) with this id yet.</summary>
    public bool IsQueued(uint id)
    {
        lock (_gate)
        {
            foreach (var lane in Lanes)
            {
                if (lane.InFlight is { Arrived: false } f && f.Id == id) return true;
                foreach (var i in lane.Queue) if (i.Id == id) return true;
            }
            return false;
        }
    }

    /// <summary>True when the packet with this id was given up: refused, or never confirmed.</summary>
    public bool IsFailed(uint id)
    {
        lock (_gate) { return Lanes.Any(l => l.Failed.ContainsKey(id)); }
    }

    /// <summary>The packet when it was given up because the relay never confirmed it (it may have arrived); else null.</summary>
    public MeshPublish? Unconfirmed(uint packetId)
    {
        lock (_gate) { return _mesh.Failed.GetValueOrDefault(packetId) as MeshPublish; }
    }

    /// <summary>The <c>web/</c> message when it was given up because the relay never confirmed it (it may have arrived); else null.</summary>
    public WebPublish? UnconfirmedWeb(uint id)
    {
        lock (_gate) { return _web.Failed.GetValueOrDefault(id) as WebPublish; }
    }

    /// <summary>Forgets that this packet was given up (it is being sent again). False when it was not given up.</summary>
    public bool ForgetFailed(uint id)
    {
        lock (_gate) { return Lanes.Aggregate(false, (any, l) => l.Failed.Remove(id) | any); }
    }

    /// <summary>
    /// The relay has this packet (it sent us our own copy): it is not sent again and not given up. False when it was neither
    /// waiting nor given up. Raises nothing.
    /// </summary>
    public bool MarkArrived(uint id)
    {
        lock (_gate)
        {
            foreach (var lane in Lanes)
            {
                if (lane.Failed.Remove(id)) return true;
                if (lane.InFlight is { Arrived: false } f && f.Id == id) { f.Arrived = true; return true; }
                for (var n = lane.Queue.First; n is not null; n = n.Next)
                {
                    if (n.Value.Id != id) continue;
                    lane.Queue.Remove(n);
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Queues a packet; it goes out as soon as the pacing (and the connection) allows, maybe right away.
    /// Throws <see cref="ArgumentException"/> for a packet the relay could never accept, so the caller hears about it.
    /// </summary>
    /// <param name="slot">Narrows what a waiting packet of the same <paramref name="kind"/> is replaced by (a request's slot is its target node).</param>
    /// <param name="maxAge">After this long unsent the packet is dropped without a word: sent late it would only cost airtime.</param>
    public void Enqueue(MeshPublish publish, OutboundKind kind, uint? slot = null, TimeSpan? maxAge = null)
    {
        ArgumentNullException.ThrowIfNull(publish);
        if (publish.Payload is null || publish.Topic is null || !publish.Topic.StartsWith("msh/", StringComparison.Ordinal))
            throw new ArgumentException("Outbound packets need a payload and a topic within msh/.", nameof(publish));
        if (kind is OutboundKind.WebText or OutboundKind.WebNodeInfo or OutboundKind.WebPosition or OutboundKind.WebAck)
            throw new ArgumentException("A web/ message goes through EnqueueWeb.", nameof(kind));
        bool start;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeCts.IsCancellationRequested, this);
            var replaced = false;
            if (kind != OutboundKind.Text)
            {
                for (var n = _mesh.Queue.First; n is not null; n = n.Next)
                {
                    if (n.Value.Kind != kind || n.Value.Slot != slot) continue;
                    n.Value.Mesh = publish; // keep its place in line, send the newer one
                    n.Value.FirstTryUtc = null; n.Value.Tries = 0; // a new packet
                    replaced = true;
                    break;
                }
            }
            if (!replaced) _mesh.Queue.AddLast(new Item(publish, null, kind, slot, maxAge is { } age ? Clock() + age : null));
            start = !_mesh.Running;
            _mesh.Running = true;
        }
        RaiseChanged();
        if (start) _ = RunAsync(_mesh, _disposeCts.Token);
    }

    /// <summary>Takes what waits of these kinds back, in both lanes; what is on its way already cannot be. Not for texts, which report a failure.</summary>
    public void Drop(params OutboundKind[] kinds)
    {
        var dropped = false;
        lock (_gate)
        {
            foreach (var queue in new[] { _mesh.Queue, _web.Queue })
                for (var n = queue.First; n is not null;)
                {
                    var next = n.Next;
                    if (Array.IndexOf(kinds, n.Value.Kind) >= 0) { queue.Remove(n); dropped = true; }
                    n = next;
                }
        }
        if (dropped) RaiseChanged();
    }

    /// <summary>
    /// Queues a <c>web/</c> message in its own lane (<paramref name="kind"/> is <see cref="OutboundKind.WebText"/>,
    /// <see cref="OutboundKind.WebNodeInfo"/>, <see cref="OutboundKind.WebPosition"/> or <see cref="OutboundKind.WebAck"/>). A text goes before
    /// every waiting <c>nodeinfo</c> and position, and those before every waiting <c>ack</c>; each keeps its order among its own kind. Throws
    /// <see cref="ArgumentException"/> for a topic that is not a <c>web/</c> one.
    /// </summary>
    public void EnqueueWeb(WebPublish publish, OutboundKind kind)
    {
        ArgumentNullException.ThrowIfNull(publish);
        if (kind is not (OutboundKind.WebText or OutboundKind.WebNodeInfo or OutboundKind.WebPosition or OutboundKind.WebAck))
            throw new ArgumentException("Only a web/ text, nodeinfo, position or ack goes into the web/ lane.", nameof(kind));
        if (publish.Payload is null || !WebTopic.TryParse(publish.Topic, out _))
            throw new ArgumentException("A web/ message needs a payload and a web/ topic.", nameof(publish));
        bool start;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeCts.IsCancellationRequested, this);
            Place(_web, new Item(null, publish, kind, null, null), retry: false);
            start = !_web.Running;
            _web.Running = true;
        }
        RaiseChanged();
        if (start) _ = RunAsync(_web, _disposeCts.Token);
    }

    /// <summary>
    /// Swaps a <c>web/</c> message that still waits and was never tried for a newer one, in its place. False when it is gone,
    /// in flight or tried: the caller then sends the newer one as a message of its own.
    /// </summary>
    public bool ReplaceWaiting(uint id, WebPublish newer)
    {
        ArgumentNullException.ThrowIfNull(newer);
        if (newer.Payload is null || !WebTopic.TryParse(newer.Topic, out _))
            throw new ArgumentException("A web/ message needs a payload and a web/ topic.", nameof(newer));
        lock (_gate)
        {
            for (var n = _web.Queue.First; n is not null; n = n.Next)
            {
                if (n.Value.Id != id || !n.Value.Untried) continue;
                n.Value.Web = newer;
                return true;
            }
            return false;
        }
    }

    /// <summary>Where a <c>web/</c> message stands in line: a text goes first, then a <c>nodeinfo</c> or a position, then an <c>ack</c>.</summary>
    private static int Rank(OutboundKind kind) => kind switch { OutboundKind.WebNodeInfo or OutboundKind.WebPosition => 1, OutboundKind.WebAck => 2, _ => 0 };

    /// <summary>
    /// Puts an item in its lane's line (caller holds the gate). In the <c>web/</c> lane a new item goes before the first waiting
    /// one of a later rank (see <see cref="Rank"/>), so it is last of its own kind; one that is tried again goes before the
    /// first of its own rank, ahead of the newer ones.
    /// </summary>
    private static void Place(Lane lane, Item item, bool retry)
    {
        if (!lane.Web) { if (retry) lane.Queue.AddFirst(item); else lane.Queue.AddLast(item); return; }
        var rank = Rank(item.Kind);
        for (var n = lane.Queue.First; n is not null; n = n.Next)
        {
            var other = Rank(n.Value.Kind);
            if (retry ? other < rank : other <= rank) continue;
            lane.Queue.AddBefore(n, item);
            return;
        }
        lane.Queue.AddLast(item);
    }

    private async Task RunAsync(Lane lane, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Wait for our turn first, so a position or NodeInfo waiting in line can still be replaced meanwhile.
                if (lane.LastSentTicks is { } last)
                {
                    var wait = TimeSpan.FromMilliseconds(last + (long)IntervalOf(lane).TotalMilliseconds - Environment.TickCount64);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
                }

                Item item;
                lock (_gate)
                {
                    if (lane.Queue.First is null) { lane.Running = false; return; }
                    item = lane.Queue.First.Value;
                    lane.Queue.RemoveFirst();
                    lane.InFlight = item;
                }
                if (item.ExpiresUtc is { } expires && Clock() >= expires)
                {
                    lock (_gate) { lane.InFlight = null; }
                    RaiseChanged();
                    continue;
                }

                if (!item.IsState && item.FirstTryUtc is { } first && Clock() - first >= GiveUpAfter)
                {
                    GiveUp(item, null, lane);
                    continue;
                }

                // The relay could not confirm our key: nothing goes out on web/, and nothing would ever help it.
                if (lane.Web && _mqtt.WebDm == WebDmStatus.Unproven)
                {
                    GiveUp(item, null, lane);
                    continue;
                }

                var started = Clock();
                try
                {
                    await (item.Web is { } web ? _mqtt.PublishWebAsync(web.Topic, web.Payload, ct) : _mqtt.PublishAsync(item.Topic, item.Payload, item.Mesh!.Headers, ct)).ConfigureAwait(false);
                }
                catch (ArgumentException ex)
                {
                    // Can never succeed: give it up, or it would block the queue forever.
                    GiveUp(item, ex, lane);
                    continue;
                }
                catch (BroadcastRefusedException ex) when (!item.Arrived)
                {
                    // Trying again would only ask again. Held back by our own gate after a try that was never confirmed, it may be on
                    // the air: then it counts as unconfirmed, and nothing goes out in its place.
                    GiveUp(item, ex, lane, ex.ByRelay || item.Tries == 0 ? ex.Reason : BroadcastRefusal.None);
                    continue;
                }
                catch (Exception) when (item.Arrived)
                {
                    // Our own copy came back meanwhile: as good as a confirmation.
                }
                catch (PublishUnconfirmedException ex)
                {
                    item.FirstTryUtc ??= started;
                    var tired = ++item.Tries >= MaxTries;
                    if (tired && !item.IsState) { GiveUp(item, ex, lane); continue; }
                    if (tired) { item.Tries = 0; _logger.LogInformation("Our {Kind} is not confirmed; it tries again after the packets behind it", item.Kind); }
                    _logger.LogInformation("Publish not confirmed (try {Try} of {Max}); sending it again once connected: {Message}", item.Tries, MaxTries, ex.InnerException?.Message ?? ex.Message);
                    Requeue(item, lane, last: tired);
                    if (_mqtt.IsConnected) await Task.Delay(ConnectedRetryDelay, ct).ConfigureAwait(false); // a dying connection says so soon
                    await WaitForConnectionAsync(ct, item).ConfigureAwait(false);
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    if (_mqtt.IsConnected)
                    {
                        // Connected but the send failed: retry a few times with a pause (never a tight loop on the
                        // UI thread), then give it up so the packets behind it can go.
                        if (++item.ConnectedFailures >= MaxConnectedFailures) { GiveUp(item, ex, lane); continue; }
                        _logger.LogInformation("Publish failed while connected (attempt {Attempt} of {Max}): {Message}", item.ConnectedFailures, MaxConnectedFailures, ex.Message);
                        Requeue(item, lane);
                        await Task.Delay(ConnectedRetryDelay, ct).ConfigureAwait(false);
                        continue;
                    }
                    // Not connected: keep it first in line and try again once the relay is back.
                    _logger.LogInformation("Publish deferred until the relay is reachable: {Message}", ex.Message);
                    Requeue(item, lane);
                    await WaitForConnectionAsync(ct, item).ConfigureAwait(false);
                    continue;
                }

                lane.LastSentTicks = Environment.TickCount64;
                lock (_gate) { lane.InFlight = null; }
                try { OnSent?.Invoke(item.Kind, item.Id); }
                catch (Exception ex) { _logger.LogWarning(ex, "An OnSent handler failed (the packet was sent)."); }
                RaiseChanged();
            }
        }
        catch (OperationCanceledException)
        {
            // disposing
        }
        finally
        {
            lock (_gate)
            {
                if (lane.InFlight is { } stuck) { lane.Queue.AddFirst(stuck); lane.InFlight = null; }
                if (ct.IsCancellationRequested) lane.Running = false;
            }
        }
    }

    /// <summary>Puts a packet that did not get out back in line: first, or <paramref name="last"/>. A newer one of its slot that came in meanwhile takes over.</summary>
    private void Requeue(Item item, Lane lane, bool last = false)
    {
        lock (_gate)
        {
            lane.InFlight = null;
            if (item.Arrived) return; // shown to have arrived after all
            if (item.Replaceable && lane.Queue.Any(i => i.Kind == item.Kind && i.Slot == item.Slot)) return;
            if (last) lane.Queue.AddLast(item); else Place(lane, item, retry: true);
        }
    }

    private void GiveUp(Item item, Exception? ex, Lane lane, BroadcastRefusal refusal = BroadcastRefusal.None)
    {
        _logger.LogWarning(ex, "Gave up on outbound packet {PacketId} ({Kind}) after {Tries} unconfirmed tries.", item.Id, item.Kind, item.Tries);
        lock (_gate)
        {
            lane.InFlight = null;
            // The others go silently. A refused Broadcast is with nobody, however often it was tried before.
            if (item.ReportsFailure && !item.Arrived)
                lane.Failed[item.Id] = item.Tries > 0 && refusal == BroadcastRefusal.None ? (object?)item.Mesh ?? item.Web : null;
        }
        if (!item.Arrived)
        {
            try { OnGivenUp?.Invoke(item.Kind, item.Id, refusal); }
            catch (Exception handler) { _logger.LogWarning(handler, "An OnGivenUp handler failed"); }
        }
        RaiseChanged();
    }

    /// <summary>Waits until connected, but no longer than <paramref name="item"/> may still go out once it was tried.</summary>
    private async Task WaitForConnectionAsync(CancellationToken ct, Item item)
    {
        var wait = ReconnectPoll;
        if (!item.IsState && item.FirstTryUtc is { } first && first + GiveUpAfter - Clock() is var left && left < wait) wait = (left > TimeSpan.Zero ? left : TimeSpan.Zero) + TimeSpan.FromMilliseconds(20); // timers may fire a little early
        TaskCompletionSource tcs;
        lock (_gate) { tcs = _connected ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); }
        if (_mqtt.IsConnected) return;
        // The event is the fast path; the poll covers a connection that came back without us hearing about it.
        await Task.WhenAny(tcs.Task, Task.Delay(wait, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private void OnConnection(bool connected)
    {
        if (!connected) return;
        TaskCompletionSource? tcs;
        lock (_gate) { tcs = _connected; _connected = null; }
        tcs?.TrySetResult();
    }

    public void Dispose()
    {
        _mqtt.OnConnectionStatusChanged -= OnConnection;
        _disposeCts.Cancel(); // not disposed: the send loop may still read its token
    }
}
