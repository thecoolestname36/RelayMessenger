using RelayMessenger.Shared;
using RelayMessenger.Server.Broker;

namespace RelayMessenger.Server.History;

/// <summary>
/// Where a <see cref="HistoryStreamer"/> puts what it streams: one web session's send queue. Implemented over MQTTnet
/// by the relay (<c>MqttSessionStatus.TryEnqueueApplicationMessage</c>); tests use a fake. Everything is synchronous and
/// non-blocking, and called with the streamer's lock held, so an implementation must not call back into the streamer
/// from another thread and wait for it. (Acknowledgments may be reported from any thread, including from inside a call.)
/// RADIO SAFETY: a sink is only ever a web session's queue, never the broker's publish path.
/// </summary>
public interface ISessionSink
{
    /// <summary>
    /// Queues one stored packet for this session only: QoS 1 on <paramref name="topic"/> with
    /// <paramref name="payload"/> untouched and the user properties <c>relay-time-ms</c> (<paramref name="relayTimeMs"/>),
    /// <c>relay-replay</c> = 1 and <c>relay-hole</c> (<paramref name="holeTag"/>). Returns the MQTT packet id the message
    /// got (later reported to <see cref="HistoryStreamer.Acknowledge"/>), or null when the session is gone.
    /// </summary>
    ushort? EnqueuePacket(string topic, byte[] payload, long relayTimeMs, string holeTag);

    /// <summary>
    /// Queues a stream marker (<c>relay/resp</c>, QoS 0) in order with the packets. False when the session is gone.
    /// </summary>
    bool EnqueueMarker(RelayResponse marker);

    /// <summary>Disconnects the session (MQTT 5 reason code <paramref name="reasonCode"/>, for the guard 0x97). Fire and forget.</summary>
    void Disconnect(int reasonCode, string reason);
}

/// <summary>
/// The stream engine of one web session (docs/history-sync-plan.md §4, §5): streams holes of stored packets, newest
/// first, as QoS 1, paced by the client's acknowledgments. One stream at a time; <see cref="Start"/> replaces it.
/// <para>
/// There is no thread of its own and no polling: a call to <see cref="Start"/> or <see cref="Acknowledge"/> sends as
/// much as the window allows and returns; the next acknowledgment continues. All state sits behind one lock.
/// The only timer is the stall timeout.
/// </para>
/// <list type="bullet">
/// <item>Window: at most <see cref="RelayProtocol.HistoryWindow"/> unacknowledged packets, counted by packet id. Packets
/// of a replaced stream count until acknowledged.</item>
/// <item>Hole: its conversations' <see cref="ConversationStore.Snapshot"/>s are taken once, when it starts; the top is
/// fixed then (<c>before</c>, or now and at least the newest stored packet). The snapshots are walked together, newest
/// first, from the top (inclusive) down to <c>max(after, the conversation's own fromMs)</c> (exclusive). The
/// <c>done</c> marker is sent once every packet of the hole has been acknowledged (so a client that sees it has handled
/// the whole hole), then the next hole starts.</item>
/// <item>Stall: no acknowledgment for <see cref="RelayProtocol.StreamStallTimeout"/> while packets are in flight ends the
/// stream with <see cref="StreamEnds.Stalled"/> and releases its snapshots.</item>
/// <item>Guard (per engine, i.e. per connection): packets streamed may not exceed <see cref="RelayProtocol.GuardFactor"/> ×
/// what the store held at most, on this connection, for every conversation the client loaded (one that left the set was
/// streamed all the same), plus <see cref="RelayProtocol.GuardPerRequest"/> per <see cref="Start"/>. Over it:
/// the session is disconnected with 0x97 and a warning names the client.</item>
/// </list>
/// The relay never decrypts: it only moves the stored bytes.
/// </summary>
public sealed class HistoryStreamer : IDisposable
{
    /// <summary>MQTT 5 reason code "Quota exceeded" (the guard).</summary>
    public const int QuotaExceeded = 0x97;

    /// <summary>Longest stream or hole id accepted (they are the client's counters).</summary>
    public const int MaxIdLength = 64;

    private sealed class Cursor(IReadOnlyList<StoredPacket> list, int index, long lower)
    {
        public readonly IReadOnlyList<StoredPacket> List = list;
        public int Index = index;
        public readonly long Lower = lower;
        public StoredPacket Current => List[Index];
    }

    /// <summary>The packets of one hole still unacknowledged (the hole is done when it is empty and nothing is left to send).</summary>
    private sealed class HoleRun { public int Pending; }

    private sealed record HoleRequest(string Id, long After, long? Before, (ConversationId Id, long FromMs)[] Conversations);

    private sealed class Stream(string id, HoleRequest[] holes)
    {
        public readonly string Id = id;
        public readonly HoleRequest[] Holes = holes;
        public int Next;                                  // the hole being or to be streamed
        public bool Started;                              // its start marker was sent
        public string Tag = "";
        public PriorityQueue<Cursor, long>? Heap;         // newest first: priority is the negated relay time
        public HoleRun? Run;
    }

    private readonly ISessionSink _sink;
    private readonly ConversationStore _store;
    private readonly string _clientId;
    private readonly ILogger _logger;
    private readonly Func<ConversationId, int> _storedCount;
    private readonly TimeProvider _time;

    private readonly object _gate = new();
    private readonly Dictionary<ushort, HoleRun> _inflight = new();
    private ITimer? _stallTimer;
    private bool _stallArmed;
    private long _lastProgress;
    private Stream? _stream;
    private IReadOnlyCollection<ConversationId> _setIds = Array.Empty<ConversationId>();
    private bool _pumping;
    private bool _sending;                          // inside _sink.EnqueuePacket
    private readonly HashSet<ushort> _early = new(); // acknowledged before the enqueue returned its id
    private bool _disposed;
    private bool _dead; // the guard tripped or the session is gone: nothing more is streamed
    private long _sent;
    private long _starts;
    private long _limit;
    private readonly Dictionary<ConversationId, int> _most = new(); // the most stored, per conversation loaded on this connection

    /// <param name="sink">The session's queue.</param>
    /// <param name="store">The snapshots come from here, and so does the clock (<see cref="ConversationStore.NowUtc"/>).</param>
    /// <param name="clientId">Named in the guard's warning.</param>
    /// <param name="storedCount">How many packets the relay stores for a conversation (default <see cref="ConversationStore.StoredCount"/>).</param>
    /// <param name="time">Clock and timer of the stall timeout.</param>
    public HistoryStreamer(ISessionSink sink, ConversationStore store, string clientId, ILogger logger,
        Func<ConversationId, int>? storedCount = null, TimeProvider? time = null)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clientId = clientId;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _storedCount = storedCount ?? (id => store.StoredCount([id]));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Unacknowledged history packets right now (every stream's).</summary>
    public int InFlight { get { lock (_gate) return _inflight.Count; } }

    /// <summary>True while a stream has holes left to send (including a hole waiting for acknowledgments).</summary>
    public bool Active { get { lock (_gate) return _stream is not null; } }

    /// <summary>History packets sent on this connection.</summary>
    public long Sent { get { lock (_gate) return _sent; } }

    /// <summary>True once the guard tripped or the session was lost: nothing more is streamed.</summary>
    public bool Stopped { get { lock (_gate) return _dead || _disposed; } }

    /// <summary>
    /// A <c>history.stream</c> request. Replaces the current stream at the next packet (the old one ends with
    /// <see cref="StreamEnds.Replaced"/>, or <see cref="StreamEnds.Stopped"/> when <paramref name="holes"/> is empty).
    /// A malformed request (bad ids, a colon in an id, a duplicate hole or conversation, a hole with no conversations,
    /// <c>before</c> &lt; <c>after</c>) ends with <see cref="StreamEnds.BadRequest"/> and streams nothing; it still replaces
    /// the old stream. A conversation that is unknown or not in <paramref name="set"/> (e.g. a stale DM) is ignored; a hole
    /// left with none gets its start and done markers and no packets.
    /// </summary>
    /// <param name="streamId">The client's id for the stream (no colon).</param>
    /// <param name="holes">The holes in priority order.</param>
    /// <param name="set">The loaded conversations of the session's sync set, each with its <c>fromMs</c> (0 = everything stored);
    /// anything not in it is unloaded. It also decides the guard's stored count.</param>
    public void Start(string? streamId, IReadOnlyList<HoleSpec>? holes, IReadOnlyDictionary<ConversationId, long> set)
    {
        ArgumentNullException.ThrowIfNull(set);
        lock (_gate)
        {
            if (_disposed || _dead) return;
            _starts++;
            _setIds = set.Keys.ToArray();

            var old = _stream;
            _stream = null;
            var stop = holes is { Count: 0 };
            if (old is not null && !Marker(new StreamMarker(old.Id, Ended: stop ? StreamEnds.Stopped : StreamEnds.Replaced))) return;
            if (stop) return;

            var parsed = Validate(streamId, holes, set);
            if (parsed is null)
            {
                Marker(new StreamMarker(streamId ?? "", Ended: StreamEnds.BadRequest));
                return;
            }

            _stream = new Stream(streamId!, parsed);
            _limit = ComputeLimit();
            Pump();
        }
    }

    /// <summary>
    /// The client acknowledged history packet <paramref name="packetId"/> (MQTTnet's <c>ClientAcknowledgedPublishPacketAsync</c>).
    /// Ids that are not in flight are ignored. Frees window room and continues the stream.
    /// </summary>
    public void Acknowledge(ushort packetId)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (!_inflight.Remove(packetId, out var run))
            {
                if (_sending) _early.Add(packetId); // acknowledged from inside the enqueue that is still running
                return;
            }
            run.Pending--;
            _lastProgress = _time.GetTimestamp();
            if (_inflight.Count == 0) DisarmStall();
            Pump();
        }
    }

    /// <summary>The session ended: releases the stream, its snapshots and the timer. Later calls do nothing.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stream = null;
            _inflight.Clear();
            _stallArmed = false;
            _stallTimer?.Dispose();
            _stallTimer = null;
        }
    }

    // ---- the pump (always under the lock) ----

    private void Pump()
    {
        if (_pumping) return; // an acknowledgment reported from inside the sink: the running loop sees the new state
        _pumping = true;
        try
        {
            while (!_disposed && !_dead && _stream is { } s)
            {
                if (!s.Started)
                {
                    if (s.Next >= s.Holes.Length) { _stream = null; return; } // every hole sent and acknowledged
                    if (!BeginHole(s)) return;
                    continue;
                }
                if (s.Heap!.Count > 0)
                {
                    if (_inflight.Count >= RelayProtocol.HistoryWindow)
                    {
                        // The next acknowledgment continues. Packets of a stalled stream may fill the window with no timer
                        // running any more: this stream must stall too, not wait for ever.
                        if (!_stallArmed) { _lastProgress = _time.GetTimestamp(); ArmStall(RelayProtocol.StreamStallTimeout); }
                        return;
                    }
                    if (!SendNext(s)) return;
                    continue;
                }
                if (s.Run!.Pending > 0) return; // the hole is closed only once the client has handled all of it
                var hole = s.Holes[s.Next];
                if (!Marker(new StreamMarker(s.Id, hole.Id, Done: true))) return;
                s.Next++;
                s.Started = false;
                s.Heap = null;
                s.Run = null;
            }
        }
        finally { _pumping = false; }
    }

    private bool BeginHole(Stream s)
    {
        var hole = s.Holes[s.Next];
        // One snapshot per conversation, now: nothing stored later is part of this hole.
        var snaps = new (IReadOnlyList<StoredPacket> List, long Lower)[hole.Conversations.Length];
        var top = hole.Before;
        long newest = long.MinValue;
        for (var i = 0; i < snaps.Length; i++)
        {
            var list = _store.Snapshot(hole.Conversations[i].Id);
            snaps[i] = (list, Math.Max(hole.After, hole.Conversations[i].FromMs));
            if (list.Count > 0) newest = Math.Max(newest, RelayWire.ToUnixMs(list[^1].ReceivedUtc));
        }
        // Open-ended: now, but never below a packet already stored (a stamp can run a millisecond ahead of the clock).
        top ??= Math.Max(RelayWire.ToUnixMs(_store.NowUtc), newest);

        var heap = new PriorityQueue<Cursor, long>();
        foreach (var (list, lower) in snaps)
        {
            var at = LastAtOrBefore(list, top.Value); // binary search once, then walk backward
            if (at < 0) continue;
            var ms = RelayWire.ToUnixMs(list[at].ReceivedUtc);
            if (ms <= lower) continue;
            heap.Enqueue(new Cursor(list, at, lower), -ms);
        }

        s.Started = true;
        s.Tag = HoleTag.Format(s.Id, hole.Id);
        s.Heap = heap;
        s.Run = new HoleRun();
        _limit = ComputeLimit();
        return Marker(new StreamMarker(s.Id, hole.Id, AsOfMs: top.Value));
    }

    private bool SendNext(Stream s)
    {
        if (_sent + 1 > _limit)
        {
            _limit = ComputeLimit(); // the store may have grown since
            if (_sent + 1 > _limit) { Trip(); return false; }
        }

        var cursor = s.Heap!.Dequeue();
        var p = cursor.Current;
        var ms = RelayWire.ToUnixMs(p.ReceivedUtc);
        ushort? id;
        _sending = true;
        try { id = _sink.EnqueuePacket(p.Topic, p.Payload, ms, s.Tag); }
        finally { _sending = false; }
        if (id is null) { _early.Clear(); Gone(); return false; }

        _sent++;
        if (_inflight.Count == 0 || !_stallArmed) { _lastProgress = _time.GetTimestamp(); ArmStall(RelayProtocol.StreamStallTimeout); }
        if (_early.Remove(id.Value)) _lastProgress = _time.GetTimestamp(); // already acknowledged: never in flight
        else if (_inflight.TryAdd(id.Value, s.Run!)) s.Run!.Pending++;
        _early.Clear();

        cursor.Index--;
        if (cursor.Index >= 0)
        {
            var next = RelayWire.ToUnixMs(cursor.Current.ReceivedUtc);
            if (next > cursor.Lower) s.Heap.Enqueue(cursor, -next);
        }
        return true;
    }

    private bool Marker(StreamMarker marker)
    {
        if (_sink.EnqueueMarker(new RelayResponse { Op = RelayOps.Stream, Marker = marker })) return true;
        Gone();
        return false;
    }

    private long ComputeLimit()
    {
        foreach (var id in _setIds)
            if (_storedCount(id) is > 0 and var n && n > _most.GetValueOrDefault(id)) _most[id] = n;
        return RelayProtocol.GuardFactor * MostStored + RelayProtocol.GuardPerRequest * _starts;
    }

    private long MostStored => _most.Values.Sum(n => (long)n);

    private void Trip()
    {
        _logger.LogWarning(
            "History guard: {Client} was sent {Sent} history packets over {Requests} stream request(s), more than {Factor} x the {Stored} stored for what it loaded plus {PerRequest} per request; disconnecting it (quota exceeded).",
            _clientId, _sent, _starts, RelayProtocol.GuardFactor, MostStored, RelayProtocol.GuardPerRequest);
        _dead = true;
        _stream = null;
        _sink.Disconnect(QuotaExceeded, "history quota exceeded");
    }

    private void Gone()
    {
        _dead = true;
        _stream = null;
    }

    // ---- stall ----

    private void ArmStall(TimeSpan due)
    {
        if (_disposed) return;
        _stallArmed = true;
        _stallTimer ??= _time.CreateTimer(_ => OnStallTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _stallTimer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void DisarmStall()
    {
        if (!_stallArmed) return;
        _stallArmed = false;
        _stallTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void OnStallTimer()
    {
        lock (_gate)
        {
            if (_disposed || !_stallArmed) return;
            _stallArmed = false;
            if (_inflight.Count == 0) return;

            var idle = _time.GetElapsedTime(_lastProgress);
            if (idle < RelayProtocol.StreamStallTimeout) { ArmStall(RelayProtocol.StreamStallTimeout - idle); return; }

            if (_stream is { } s)
            {
                _stream = null; // released: its snapshots go with it
                _logger.LogInformation("History stream {Stream} of {Client} stalled (no acknowledgment for {Timeout}).", s.Id, _clientId, RelayProtocol.StreamStallTimeout);
                Marker(new StreamMarker(s.Id, Ended: StreamEnds.Stalled));
            }
        }
    }

    // ---- request checks and snapshot search ----

    private HoleRequest[]? Validate(string? streamId, IReadOnlyList<HoleSpec>? holes, IReadOnlyDictionary<ConversationId, long> set)
    {
        if (!ValidId(streamId) || holes is null) return null;
        var result = new HoleRequest[holes.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < holes.Count; i++)
        {
            var h = holes[i];
            if (h is null || !ValidId(h.Id) || !seen.Add(h.Id)) return null;
            if (h.Before is { } before && before < h.After) return null;
            if (h.Conversations is not { Length: > 0 }) return null;

            var conversations = new List<(ConversationId, long)>(h.Conversations.Length);
            var ids = new HashSet<ConversationId>();
            foreach (var text in h.Conversations)
            {
                // Unknown, unparseable or not loaded (e.g. a stale DM the set skipped): ignored, so it cannot cut the
                // client off from the rest. A hole left with none streams nothing and is answered as an empty hole.
                if (!ConversationId.TryParse(text, out var id) || !set.TryGetValue(id, out var from))
                {
                    _logger.LogDebug("History stream {Stream} of {Client}: ignored '{Conversation}' in hole {Hole} (not in the loaded set).", streamId, _clientId, text, h.Id);
                    continue;
                }
                if (!ids.Add(id)) return null; // twice in one hole would stream it twice
                conversations.Add((id, from));
            }
            result[i] = new HoleRequest(h.Id, h.After, h.Before, conversations.ToArray());
        }
        return result;
    }

    private static bool ValidId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= MaxIdLength && !id.Contains(':');

    /// <summary>The index of the newest packet with relay time at or before <paramref name="topMs"/>, or -1.</summary>
    private static int LastAtOrBefore(IReadOnlyList<StoredPacket> list, long topMs)
    {
        int lo = 0, hi = list.Count - 1, found = -1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (RelayWire.ToUnixMs(list[mid].ReceivedUtc) <= topMs) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return found;
    }
}
