using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>What an outbound packet is, for pacing: a newer position or NodeInfo replaces one still waiting.</summary>
public enum OutboundKind
{
    Text,
    Position,
    NodeInfo,
}

/// <summary>
/// Paces everything this client publishes to the relay: at most one publish per <see cref="Interval"/> (the shared
/// <see cref="RelayProtocol.ClientSendInterval"/>, 1 s, or longer if the relay asks for it in its CONNACK), first in,
/// first out. The relay disconnects a web client that goes over its own (looser) limit, so this keeps us well inside it.
/// <para>
/// Packets are built (and encrypted) when queued; this only decides when they go out. While the relay is unreachable
/// they wait and go out, still in order, once it is back. A position or NodeInfo still waiting is replaced by a newer
/// one (only the latest matters). Queued packets live in memory: a reload loses them.
/// </para>
/// <para>
/// A packet is given up (and reported by <see cref="IsFailed"/>, so its bubble shows "not sent") only when it can never
/// go out: the relay rejects it as invalid (<see cref="ArgumentException"/>), or it fails <see cref="MaxConnectedFailures"/>
/// times in a row while we are connected (e.g. over the broker's packet size). Failures while disconnected never count.
/// </para>
/// </summary>
public sealed class OutboundQueue : IDisposable
{
    private static readonly TimeSpan ReconnectPoll = TimeSpan.FromSeconds(5);

    /// <summary>Wait before retrying a send that failed while connected.</summary>
    internal TimeSpan ConnectedRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Failed sends in a row, while connected, after which a packet is given up.</summary>
    public const int MaxConnectedFailures = 5;

    private sealed class Item(MeshPublish publish, OutboundKind kind)
    {
        public MeshPublish Publish { get; set; } = publish;
        public OutboundKind Kind { get; } = kind;
        public int ConnectedFailures { get; set; }
    }

    private readonly IMqttService _mqtt;
    private readonly ILogger _logger;
    private readonly TimeSpan _baseInterval;
    private readonly object _gate = new();
    private readonly LinkedList<Item> _queue = new();
    private readonly HashSet<uint> _failed = new();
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

    /// <summary>The time kept between publishes: ours, or the relay's if it asks for more.</summary>
    public TimeSpan Interval => _mqtt.MinPublishInterval > _baseInterval ? _mqtt.MinPublishInterval : _baseInterval;

    /// <summary>Packets waiting (including the one being sent).</summary>
    public int Count { get { lock (_gate) { return _queue.Count + (_inFlight is null ? 0 : 1); } } }

    /// <summary>True while the packet with this id has not been handed to the relay yet.</summary>
    public bool IsQueued(uint packetId)
    {
        lock (_gate)
        {
            if (_inFlight?.Publish.Packet.Id == packetId) return true;
            foreach (var i in _queue) if (i.Publish.Packet.Id == packetId) return true;
            return false;
        }
    }

    /// <summary>True when the packet with this id was given up and never reached the relay.</summary>
    public bool IsFailed(uint packetId)
    {
        lock (_gate) { return _failed.Contains(packetId); }
    }

    /// <summary>Forgets that this packet was given up (it is being sent again under a new id). False when it was not given up.</summary>
    public bool ForgetFailed(uint packetId)
    {
        lock (_gate) { return _failed.Remove(packetId); }
    }

    /// <summary>
    /// Queues a packet; it goes out as soon as the pacing (and the connection) allows, maybe right away.
    /// Throws <see cref="ArgumentException"/> for a packet the relay could never accept, so the caller hears about it.
    /// </summary>
    public void Enqueue(MeshPublish publish, OutboundKind kind)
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
                    if (n.Value.Kind != kind) continue;
                    n.Value.Publish = publish; // keep its place in line, send the newer one
                    replaced = true;
                    break;
                }
            }
            if (!replaced) _queue.AddLast(new Item(publish, kind));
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
                    await WaitForConnectionAsync(ct).ConfigureAwait(false);
                    continue;
                }

                _lastSentTicks = Environment.TickCount64;
                lock (_gate) { _inFlight = null; }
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

    private void Requeue(Item item)
    {
        lock (_gate)
        {
            _queue.AddFirst(item);
            _inFlight = null;
        }
    }

    private void GiveUp(Item item, Exception ex)
    {
        _logger.LogWarning(ex, "Gave up on outbound packet {PacketId} ({Kind}); it was not sent.", item.Publish.Packet.Id, item.Kind);
        lock (_gate)
        {
            _inFlight = null;
            _failed.Add(item.Publish.Packet.Id);
        }
        OnChanged?.Invoke();
    }

    private async Task WaitForConnectionAsync(CancellationToken ct)
    {
        TaskCompletionSource tcs;
        lock (_gate) { tcs = _connected ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); }
        if (_mqtt.IsConnected) return;
        // The event is the fast path; the poll covers a connection that came back without us hearing about it.
        await Task.WhenAny(tcs.Task, Task.Delay(ReconnectPoll, ct)).ConfigureAwait(false);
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
