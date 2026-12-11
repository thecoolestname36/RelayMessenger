using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>
/// What an outbound packet is, for pacing: a newer packet of the same kind (and slot) replaces one still waiting. Each kind
/// below is its own slot, so a broadcast or a reply never replaces a queued request and the other way round.
/// </summary>
public enum OutboundKind
{
    Text,
    Position,
    NodeInfo,
    /// <summary>Our names ahead of the first text we write on a channel since they changed; its slot is the channel.</summary>
    ChannelNodeInfo,
    /// <summary>A position request to one node; its slot is the node, so a second request to it replaces the first.</summary>
    PositionRequest,
    /// <summary>The answer to a NodeInfo request, sent to the asker (not our broadcast announce, which is <see cref="NodeInfo"/>).</summary>
    NodeInfoReply,
    /// <summary>
    /// The answer to a position request, sent to the asker (not our broadcast, which is <see cref="Position"/>), so neither
    /// replaces the other. At most one waits at a time: a request that comes in while one waits is ignored (reply throttle).
    /// </summary>
    PositionReply,
    /// <summary>A waypoint made, changed or deleted; its slot is the waypoint, so only its latest state goes out.</summary>
    Waypoint,
    /// <summary>A request for one node's user info; its slot is the node.</summary>
    NodeInfoRequest,
    /// <summary>Our acknowledgment of a direct message; its slot is the message, so each has its own.</summary>
    Ack,
}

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
/// A packet is given up (and reported by <see cref="IsFailed"/>, so its bubble shows "Failed to deliver to mesh") when it can never
/// go out: the relay rejects it as invalid (<see cref="ArgumentException"/>), or it fails <see cref="MaxConnectedFailures"/>
/// times while we are connected (the relay refuses it), or it stayed unconfirmed (above).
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

    private sealed class Item(MeshPublish publish, OutboundKind kind, uint? slot, DateTime? expiresUtc)
    {
        public DateTime? ExpiresUtc { get; } = expiresUtc;
        public MeshPublish Publish { get; set; } = publish;
        public OutboundKind Kind { get; } = kind;
        public uint? Slot { get; } = slot;
        public int ConnectedFailures { get; set; }
        /// <summary>When it first went out without being confirmed; null while it never did.</summary>
        public DateTime? FirstTryUtc { get; set; }
        public int Tries { get; set; }
        /// <summary>The relay sent us our own copy of it: it has it, whatever becomes of this send.</summary>
        public bool Arrived { get; set; }
        /// <summary>The latest state of something, not an event: it never gets too old to send, a newer one replaces it.</summary>
        public bool IsState => Kind is OutboundKind.NodeInfo or OutboundKind.ChannelNodeInfo or OutboundKind.Waypoint;
    }

    private readonly IMqttService _mqtt;
    private readonly ILogger _logger;
    private readonly TimeSpan _baseInterval;
    private readonly object _gate = new();
    private readonly LinkedList<Item> _queue = new();
    /// <summary>Texts given up, by packet id; with the packet when the relay may have it all the same (it was never confirmed).</summary>
    private readonly Dictionary<uint, MeshPublish?> _failed = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private Item? _inFlight;
    private bool _running;
    private long? _lastSentTicks;
    private TaskCompletionSource? _connected;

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

    /// <summary>Raised after the relay confirmed a packet, with its kind (the header's location pin pulses on positions) and packet id.</summary>
    public event Action<OutboundKind, uint>? OnSent;

    /// <summary>The time kept between publishes: ours, or the relay's if it asks for more.</summary>
    public TimeSpan Interval => _mqtt.MinPublishInterval > _baseInterval ? _mqtt.MinPublishInterval : _baseInterval;

    /// <summary>Packets waiting (including the one being sent).</summary>
    public int Count { get { lock (_gate) { return _queue.Count + (_inFlight is null ? 0 : 1); } } }

    /// <summary>How many packets of this kind are waiting.</summary>
    public int CountOf(OutboundKind kind)
    {
        lock (_gate) { return _queue.Count(i => i.Kind == kind) + (_inFlight?.Kind == kind ? 1 : 0); }
    }

    /// <summary>True while the relay has not confirmed the packet with this id yet.</summary>
    public bool IsQueued(uint packetId)
    {
        lock (_gate)
        {
            if (_inFlight is { Arrived: false } f && f.Publish.Packet.Id == packetId) return true;
            foreach (var i in _queue) if (i.Publish.Packet.Id == packetId) return true;
            return false;
        }
    }

    /// <summary>True when the packet with this id was given up: refused, or never confirmed.</summary>
    public bool IsFailed(uint packetId)
    {
        lock (_gate) { return _failed.ContainsKey(packetId); }
    }

    /// <summary>The packet when it was given up because the relay never confirmed it (it may have arrived); else null.</summary>
    public MeshPublish? Unconfirmed(uint packetId)
    {
        lock (_gate) { return _failed.GetValueOrDefault(packetId); }
    }

    /// <summary>Forgets that this packet was given up (it is being sent again). False when it was not given up.</summary>
    public bool ForgetFailed(uint packetId)
    {
        lock (_gate) { return _failed.Remove(packetId); }
    }

    /// <summary>
    /// The relay has this packet (it sent us our own copy): it is not sent again and not given up. False when it was neither
    /// waiting nor given up. Raises nothing.
    /// </summary>
    public bool MarkArrived(uint packetId)
    {
        lock (_gate)
        {
            if (_failed.Remove(packetId)) return true;
            if (_inFlight is { Arrived: false } f && f.Publish.Packet.Id == packetId) { f.Arrived = true; return true; }
            for (var n = _queue.First; n is not null; n = n.Next)
            {
                if (n.Value.Publish.Packet.Id != packetId) continue;
                _queue.Remove(n);
                return true;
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
        bool start;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeCts.IsCancellationRequested, this);
            var replaced = false;
            if (kind != OutboundKind.Text)
            {
                for (var n = _queue.First; n is not null; n = n.Next)
                {
                    if (n.Value.Kind != kind || n.Value.Slot != slot) continue;
                    n.Value.Publish = publish; // keep its place in line, send the newer one
                    n.Value.FirstTryUtc = null; n.Value.Tries = 0; // a new packet
                    replaced = true;
                    break;
                }
            }
            if (!replaced) _queue.AddLast(new Item(publish, kind, slot, maxAge is { } age ? Clock() + age : null));
            start = !_running;
            _running = true;
        }
        OnChanged?.Invoke();
        if (start) _ = RunAsync(_disposeCts.Token);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Wait for our turn first, so a position or NodeInfo waiting in line can still be replaced meanwhile.
                if (_lastSentTicks is { } last)
                {
                    var wait = TimeSpan.FromMilliseconds(last + (long)Interval.TotalMilliseconds - Environment.TickCount64);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
                }

                Item item;
                lock (_gate)
                {
                    if (_queue.First is null) { _running = false; return; }
                    item = _queue.First.Value;
                    _queue.RemoveFirst();
                    _inFlight = item;
                }
                if (item.ExpiresUtc is { } expires && Clock() >= expires)
                {
                    lock (_gate) { _inFlight = null; }
                    OnChanged?.Invoke();
                    continue;
                }

                if (!item.IsState && item.FirstTryUtc is { } first && Clock() - first >= GiveUpAfter)
                {
                    GiveUp(item, null);
                    continue;
                }

                var started = Clock();
                try
                {
                    await _mqtt.PublishAsync(item.Publish.Topic, item.Publish.Payload, ct).ConfigureAwait(false);
                }
                catch (ArgumentException ex)
                {
                    // Can never succeed: give it up, or it would block the queue forever.
                    GiveUp(item, ex);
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
                    if (tired && !item.IsState) { GiveUp(item, ex); continue; }
                    if (tired) { item.Tries = 0; _logger.LogInformation("Our {Kind} is not confirmed; it tries again after the packets behind it", item.Kind); }
                    _logger.LogInformation("Publish not confirmed (try {Try} of {Max}); sending it again once connected: {Message}", item.Tries, MaxTries, ex.InnerException?.Message ?? ex.Message);
                    Requeue(item, last: tired);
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
                        if (++item.ConnectedFailures >= MaxConnectedFailures) { GiveUp(item, ex); continue; }
                        _logger.LogInformation("Publish failed while connected (attempt {Attempt} of {Max}): {Message}", item.ConnectedFailures, MaxConnectedFailures, ex.Message);
                        Requeue(item);
                        await Task.Delay(ConnectedRetryDelay, ct).ConfigureAwait(false);
                        continue;
                    }
                    // Not connected: keep it first in line and try again once the relay is back.
                    _logger.LogInformation("Publish deferred until the relay is reachable: {Message}", ex.Message);
                    Requeue(item);
                    await WaitForConnectionAsync(ct, item).ConfigureAwait(false);
                    continue;
                }

                _lastSentTicks = Environment.TickCount64;
                lock (_gate) { _inFlight = null; }
                try { OnSent?.Invoke(item.Kind, item.Publish.Packet.Id); }
                catch (Exception ex) { _logger.LogWarning(ex, "An OnSent handler failed (the packet was sent)."); }
                OnChanged?.Invoke();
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
                if (_inFlight is { } stuck) { _queue.AddFirst(stuck); _inFlight = null; }
                if (ct.IsCancellationRequested) _running = false;
            }
        }
    }

    /// <summary>Puts a packet that did not get out back in line: first, or <paramref name="last"/>. A newer one of its slot that came in meanwhile takes over.</summary>
    private void Requeue(Item item, bool last = false)
    {
        lock (_gate)
        {
            _inFlight = null;
            if (item.Arrived) return; // shown to have arrived after all
            if (item.Kind != OutboundKind.Text && _queue.Any(i => i.Kind == item.Kind && i.Slot == item.Slot)) return;
            if (last) _queue.AddLast(item); else _queue.AddFirst(item);
        }
    }

    private void GiveUp(Item item, Exception? ex)
    {
        _logger.LogWarning(ex, "Gave up on outbound packet {PacketId} ({Kind}) after {Tries} unconfirmed tries.", item.Publish.Packet.Id, item.Kind, item.Tries);
        lock (_gate)
        {
            _inFlight = null;
            if (item.Kind == OutboundKind.Text && !item.Arrived) _failed[item.Publish.Packet.Id] = item.Tries > 0 ? item.Publish : null; // the others go silently
        }
        OnChanged?.Invoke();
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
