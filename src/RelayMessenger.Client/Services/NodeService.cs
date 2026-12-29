using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>A node's identity as announced by NODEINFO.</summary>
public sealed record MeshUser(uint NodeNum, string LongName, string ShortName, byte[]? PublicKey, string HwModel, DateTime LastSeenUtc, string Role = "");

/// <summary>
/// A node's latest device metrics (TELEMETRY_APP <c>DeviceMetrics</c>). <paramref name="BatteryLevel"/> is 0-100, or
/// above 100 when on external power; null fields were not reported.
/// </summary>
public sealed record NodeTelemetry(uint NodeNum, uint? BatteryLevel, float? Voltage, float? ChannelUtilization, float? AirUtilTx, DateTime ReceivedUtc);

/// <summary>A channel name and when (packet time) the packet that put it there was received.</summary>
public sealed record ChannelStamp(string Channel, DateTime AtUtc);

/// <summary>How many hops away a node was in its latest packet (<c>hop_start - hop_limit</c>).</summary>
public sealed record NodeHops(uint NodeNum, int Hops, DateTime ReceivedUtc);

/// <summary>A reported radio link: <paramref name="To"/> was heard by <paramref name="From"/> (NEIGHBORINFO) at <paramref name="Snr"/> dB.</summary>
public sealed record NodeLink(uint From, uint To, float Snr, DateTime ReceivedUtc);

/// <summary>
/// A Meshtastic waypoint (a named point shared on the mesh). <paramref name="ExpiresUtc"/> null = never.
/// <paramref name="LockedTo"/> is the only node allowed to change or delete it (0 = anyone).
/// <paramref name="Channel"/> is the channel it came from (null for a direct message or when unknown); the map shows only the primary channel's.
/// </summary>
public sealed record MeshWaypoint(uint Id, uint From, double Latitude, double Longitude, string Name, string Description, int Icon, DateTime? ExpiresUtc, DateTime ReceivedUtc, uint LockedTo = 0, string? Channel = null)
{
    /// <summary>Whether <paramref name="nodeNum"/> may change or delete it (Meshtastic: unlocked, or locked to that node).</summary>
    public bool IsModifiableBy(uint nodeNum) => LockedTo == 0 || LockedTo == nodeNum;
}

/// <summary>
/// Client-side node database: positions, the user directory, keys, waypoints, telemetry. It mirrors the Meshtastic Android
/// app's node database and is saved in localStorage (<see cref="LoadAsync"/>, throttled saves), so nodes survive a reload.
/// <para>
/// Every update carries the packet's <b>relay time</b> (<c>relay-time-ms</c>, stamped by the relay, which clients cannot
/// forge). It orders keys (the earliest key the relay saw for a node is its key, whatever order packets arrive in) and
/// decides what a "Remove node" forgets (anything the relay saw at or before the removal). Positions and names stay
/// last-write-wins on the sender's own timestamps.
/// </para>
/// </summary>
public sealed class NodeService
{
    /// <summary>The most node records kept; the longest-unheard are dropped first. Removal records do not count.</summary>
    public const int MaxRecords = 2000;

    /// <summary>
    /// The most removal records kept (a node number and a time each), apart from <see cref="MaxRecords"/>: dropping one would
    /// let replayed history bring that node back, so the cap is high and the oldest removals go first.
    /// </summary>
    public const int MaxRemovals = 20_000;

    /// <summary>The most waypoints kept: anyone on a channel can make them, each with an id of its own.</summary>
    public const int MaxWaypoints = 500;

    /// <summary>"Clean node database" never goes below this many days (as in the Android app).</summary>
    public const int MinCleanDays = 7;

    private const string StorageKey = "node_db";
    private const int DbVersion = 1;
    private static readonly TimeSpan HeardDirtyStep = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions Json = new()
    {
        TypeInfoResolver = AppJson.Resolver,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger<NodeService> _logger;
    private readonly IStorageInterop? _storage;
    private readonly ISavedRows? _rows;
    private readonly ConcurrentDictionary<uint, NodeStateModel> _nodes = new();
    private readonly ConcurrentDictionary<uint, MeshUser> _users = new();
    private readonly ConcurrentDictionary<uint, NodeLink[]> _links = new();
    private readonly ConcurrentDictionary<uint, DateTime> _linkStamps = new();
    private readonly ConcurrentDictionary<uint, DateTime> _waypointStamps = new(); // newest report per id, deletions included
    private readonly ConcurrentDictionary<uint, MeshWaypoint> _waypoints = new();
    private readonly ConcurrentDictionary<uint, NodeTelemetry> _telemetry = new();
    private readonly ConcurrentDictionary<uint, NodeHops> _hops = new();
    private readonly ConcurrentDictionary<uint, HeardAt> _heard = new(); // newest packet of any kind per node, on the mesh or Direct
    // Newest position per node and channel. The map shows the primary channel only, and a newer report on another channel
    // must not hide the node's primary one (the single _nodes entry is the newest across all channels).
    private readonly ConcurrentDictionary<(uint Node, string Channel), NodeStateModel> _channelNodes = new();
    // Newest position per node that came in a direct message: a source of its own, not a channel (a channel may be named anything).
    private readonly ConcurrentDictionary<uint, NodeStateModel> _dmNodes = new();
    // Where each node's overall position (_nodes) came from: a DM (Channel null) or a channel; no entry = no source is known
    // (a position without one, or the overall position as it was loaded). It settles a tie without looking at every report.
    private readonly ConcurrentDictionary<uint, string?> _overallFrom = new();
    // The channel to send a node requests on (position, user info), as a radio keeps it: the one its latest NODEINFO arrived
    // on (_infoChannels, ordered by that NODEINFO's own time like the name), else the one we last heard it on (_heardChannels).
    private readonly ConcurrentDictionary<uint, ChannelStamp> _infoChannels = new();
    private readonly ConcurrentDictionary<uint, ChannelStamp> _heardChannels = new();
    // Every channel a packet of the node ever came in on: there it can learn who we are.
    private readonly ConcurrentDictionary<uint, string[]> _heardOn = new();

    // Keys and removal floors. Guarded by _db: a key decision reads and writes several things together.
    private sealed record KeyState(byte[]? Key, long KeyAtMs, byte[]? Offered, long OfferedAtMs);
    private readonly object _db = new();
    private readonly Dictionary<uint, KeyState> _keys = new();
    private readonly Dictionary<uint, long> _removed = new(); // node -> relay time (ms) of its removal
    // When the person was first seen on the web app (relay time, ms), the earliest known. It belongs to the key on record, so
    // it is only ever set with one, and goes when that key changes or the node is dropped.
    private readonly Dictionary<uint, long> _webSince = new();
    // The names on record came sealed on web/, with a message of this relay time (ms): a newer one replaces them, and any NODEINFO
    // does. No entry: they came with a NODEINFO, or with a contact link, which any sealed name replaces.
    private readonly Dictionary<uint, long> _sealedNamesAt = new();
    // Old numbers of a node now seen under its firmware 2.8 number (crc32 of its key): old number -> that key. In memory
    // only, as in the Android app: a key in a NODEINFO is an unauthenticated hint, so it never deletes anything for good.
    // Replayed history rebuilds it each session.
    private readonly Dictionary<uint, byte[]> _stale = new();
    // The key a retired old number announced, kept (and saved) only to decrypt its DMs: chat is not saved, so after a
    // reload its DMs come back from relay history and must still open even if its NODEINFO is not replayed. Unlike
    // _stale it hides nothing and deletes nothing. Dropped with the number's other data (cap, removal) and when the
    // number is announced with a key it may use again.
    private readonly Dictionary<uint, byte[]> _retiredKeys = new();

    private readonly object _loadGate = new();
    private Task? _loadTask;
    private int _saveScheduled;
    private int _changes, _savedChanges; // changes so far, and how many of them the last finished save holds
    private int _saveRun; // the newest save: an older one still working in slices gives up
    private readonly Dictionary<uint, (DbNode Node, string Json)> _savedNodes = new(); // each record as last written as JSON; under _db

    public NodeService(ILogger<NodeService> logger, IStorageInterop? storage = null, ISavedRows? rows = null)
    {
        _logger = logger;
        _storage = storage;
        _rows = rows;
    }

    public event Action? OnNodesUpdated;

    /// <summary>Now on the relay's clock, used when an update carries no relay time. The router points this at the relay clock offset.</summary>
    internal Func<DateTime> RelayNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>
    /// The nodes the user has a conversation with. Their record holds the key the conversation is pinned to, so they are never
    /// dropped to make room, however long unheard (someone who only writes Direct messages is never heard on the mesh). Null
    /// while the conversations are not known yet. The router sets it.
    /// </summary>
    internal Func<IReadOnlyCollection<uint>?> Contacts { get; set; } = () => [];

    /// <summary>How long a change waits before it is saved (changes in between share one save). Tests shorten it.</summary>
    internal TimeSpan SaveDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a timed save works before it lets the browser render and take input.</summary>
    internal TimeSpan SaveSlice { get; set; } = TimeSpan.FromMilliseconds(10);

    /// <summary>How a timed save gives the browser its turn; tests replace it.</summary>
    internal Func<Task> YieldToBrowser { get; set; } = () => Task.Delay(1);

    private static long ToMs(DateTime utc) => (long)(utc - DateTime.UnixEpoch).TotalMilliseconds;
    private static DateTime FromMs(long ms) => DateTime.UnixEpoch.AddMilliseconds(ms);

    /// <summary>
    /// True when a packet from <paramref name="node"/> is ignored: the relay saw it at or before the node's removal, or the
    /// number is an old one of a node now under its firmware 2.8 number (<see cref="IsStale"/>).
    /// </summary>
    private bool Suppressed(uint node, DateTime? relayTimeUtc)
    {
        var relayMs = ToMs(relayTimeUtc ?? RelayNow());
        lock (_db) return (_removed.TryGetValue(node, out var floor) && relayMs <= floor) || IsStale(node);
    }

    /// <summary>
    /// True while <paramref name="node"/> is an old number whose key is now held at its own canonical number. Once that
    /// canonical node is gone (removed), the old number may come back. Call under <c>_db</c>.
    /// </summary>
    private bool IsStale(uint node)
    {
        if (!_stale.TryGetValue(node, out var key)) return false;
        if (HoldsKey(MeshNodeNumber.FromPublicKey(key), key)) return true;
        _stale.Remove(node);
        return false;
    }

    /// <summary>True when <paramref name="node"/>'s recorded key is <paramref name="key"/>. Call under <c>_db</c>.</summary>
    private bool HoldsKey(uint node, byte[] key)
        => _keys.TryGetValue(node, out var s) && s.Key is { } k && k.AsSpan().SequenceEqual(key);

    /// <summary>
    /// The Android app's same-key reconciliation for firmware 2.8 renumbering (<c>ReceivedUserReducer</c>), run before a
    /// NODEINFO for <paramref name="node"/> carrying <paramref name="key"/> is applied. Returns false when it must be ignored.
    /// <list type="bullet">
    /// <item>A NODEINFO under an old number of a node already seen at <c>crc32(key)</c> is a stale presentation: ignored,
    /// and when the old number holds that key (or no key yet) its record goes and the number is marked stale, so its
    /// other replayed packets are ignored too.</item>
    /// <item>A stale number comes back only with a different key that no other node holds (Android: a different key
    /// reactivates a retired number).</item>
    /// </list>
    /// Call under <c>_db</c>.
    /// </summary>
    private bool AcceptsPresentation(uint node, byte[]? key, out bool dropped)
    {
        dropped = false;
        if (_stale.ContainsKey(node) && IsStale(node))
        {
            if (key is null || HeldElsewhere(node, key)) return false;
            _stale.Remove(node);
        }
        if (key is null) return true;
        var canonical = MeshNodeNumber.FromPublicKey(key);
        if (canonical == node || !HoldsKey(canonical, key))
        {
            _retiredKeys.Remove(node); // the number is in use again: its own recorded key decrypts from now on
            return true;
        }
        var recorded = _keys.GetValueOrDefault(node)?.Key;
        if (recorded is null || recorded.AsSpan().SequenceEqual(key))
        {
            dropped = _users.ContainsKey(node) || _nodes.ContainsKey(node) || _keys.ContainsKey(node) || _heard.ContainsKey(node);
            DropData(node);
            _stale[node] = key;
            _retiredKeys[node] = key;
            _logger.LogInformation("{Old} is an old number of {Node} (firmware 2.8 renumbering); ignoring it.", $"!{node:x8}", $"!{canonical:x8}");
        }
        return false;
    }

    /// <summary>
    /// The node somebody with this public key is, as far as the app knows: the number of the key itself when that node has it on record (firmware
    /// 2.8 and every web app), else the number it was learned with (a radio before 2.8, whose number does not follow from its key), else
    /// the key's own number.
    /// </summary>
    public uint NodeOf(byte[] key)
    {
        var own = MeshNodeNumber.FromPublicKey(key);
        lock (_db) return HoldsKey(own, key) ? own : _keys.Where(e => e.Value.Key is { } k && k.AsSpan().SequenceEqual(key)).Select(e => e.Key).DefaultIfEmpty(own).Min();
    }

    /// <summary>True when a node other than <paramref name="node"/> holds <paramref name="key"/>. Call under <c>_db</c>.</summary>
    private bool HeldElsewhere(uint node, byte[] key)
        => _keys.Any(e => e.Key != node && e.Value.Key is { } k && k.AsSpan().SequenceEqual(key));

    /// <summary>
    /// After <paramref name="node"/> took <paramref name="key"/> at its canonical number, the other numbers holding the
    /// same key are old ones of this node: their records go and they are marked stale (Android: canonical duplicate
    /// reconciled). Returns whether any went. Call under <c>_db</c>.
    /// </summary>
    private bool RetireOldNumbers(uint node, byte[] key)
    {
        if (MeshNodeNumber.FromPublicKey(key) != node || !HoldsKey(node, key)) return false;
        var old = _keys.Where(e => e.Key != node && e.Value.Key is { } k && k.AsSpan().SequenceEqual(key)).Select(e => e.Key).ToList();
        foreach (var n in old)
        {
            DropData(n);
            _stale[n] = key;
            _retiredKeys[n] = key;
            _logger.LogInformation("{Old} is an old number of {Node} (firmware 2.8 renumbering); it is replaced.", $"!{n:x8}", $"!{node:x8}");
        }
        return old.Count > 0;
    }

    /// <summary>When a node was last heard, and the time of that kind that was last news: packets that follow each other closely are measured from it.</summary>
    private readonly record struct HeardAt(DateTime Newest, DateTime News);

    /// <summary>Notes that the node was heard. True when that is news worth saving and showing (<see cref="HeardDirtyStep"/>).</summary>
    private bool Heard(uint node, DateTime when)
    {
        var news = true;
        _heard.AddOrUpdate(node, new HeardAt(when, when), (_, cur) =>
        {
            news = when - cur.News >= HeardDirtyStep;
            return new HeardAt(when > cur.Newest ? when : cur.Newest, news ? when : cur.News);
        });
        if (news) MarkDirty();
        return news;
    }

    /// <param name="channel">The channel the position came from; null for a direct message or an unknown source (never on the map's primary channel).</param>
    /// <param name="relayTimeUtc">When the relay saw the packet; null = now.</param>
    public void UpdateLocalNodeList(NodeStateModel? updatedNode, string? channel = null, DateTime? relayTimeUtc = null)
        => Record(updatedNode, channel, false, relayTimeUtc);

    /// <summary>
    /// Records a position that came in a direct message: the node's newest DM position (by its own time), kept as a source of
    /// its own and saved with the database. The main map lists it whatever channels are checked.
    /// </summary>
    public void UpdateDmPosition(NodeStateModel? updatedNode, DateTime? relayTimeUtc = null)
        => Record(updatedNode, null, true, relayTimeUtc);

    private void Record(NodeStateModel? updatedNode, string? channel, bool dm, DateTime? relayTimeUtc)
    {
        if (updatedNode == null || !GeoPoint.IsValid(updatedNode.Latitude, updatedNode.Longitude)) return;
        if (Suppressed(updatedNode.Id, relayTimeUtc)) return;

        if (string.IsNullOrWhiteSpace(updatedNode.Name) || updatedNode.Name == "Unknown")
        {
            if (_users.TryGetValue(updatedNode.Id, out var user) && !string.IsNullOrWhiteSpace(user.LongName))
                updatedNode = updatedNode with { Name = user.LongName };
        }

        var node = updatedNode;
        // The source's own record first: on a tie the node's overall position is read from the sources.
        if (dm)
            _dmNodes.AddOrUpdate(node.Id, node, (_, existing) => PositionOrder.Beats(node, null, existing, null) ? node : existing);
        else if (channel is not null)
            _channelNodes.AddOrUpdate((node.Id, channel), node, (_, existing) => PositionOrder.Beats(node, channel, existing, channel) ? node : existing);
        var known = dm || channel is not null;
        var from = dm ? null : channel;
        var took = false;
        _nodes.AddOrUpdate(node.Id, _ => { took = true; return node; }, (_, existing) => (took = BeatsOverall(node, known, from, existing)) ? node : existing);
        if (took) { if (known) _overallFrom[node.Id] = from; else _overallFrom.TryRemove(node.Id, out _); }
        Heard(node.Id, node.LastSeen);
        MarkDirty();
        OnNodesUpdated?.Invoke();
    }

    /// <summary>
    /// Whether a report replaces the node's overall position: by <see cref="PositionOrder"/>, so the node's page shows the
    /// report the map and <see cref="GetPositionSources"/> name, also when two carry the same time. A report without a source
    /// (<paramref name="known"/> false) wins only by its time or a later receipt. Constant time: it runs for every position
    /// packet, and a stream of history brings thousands whose times tie.
    /// </summary>
    private bool BeatsOverall(NodeStateModel incoming, bool known, string? from, NodeStateModel existing)
    {
        if (incoming.Timestamp != existing.Timestamp) return incoming.Timestamp > existing.Timestamp;
        if (incoming.LastSeen != existing.LastSeen) return incoming.LastSeen > existing.LastSeen;
        if (!known) return false;
        if (!_overallFrom.TryGetValue(incoming.Id, out var held)) return true; // a report with a source before one without
        return StringComparer.Ordinal.Compare(from, held) < 0;                // a DM (null) first, then the channel name
    }

    /// <summary>The node's first report by <see cref="PositionOrder"/> among its channels and its DM; null when it has none.</summary>
    private ChannelPosition? BestReport(uint nodeNum, bool withDm = true)
    {
        ChannelPosition? best = null;
        foreach (var ((node, ch), model) in _channelNodes)
            if (node == nodeNum && (best is null || PositionOrder.Beats(model, ch, best.Node, best.Channel))) best = new ChannelPosition(model, ch);
        if (withDm && _dmNodes.TryGetValue(nodeNum, out var dm) && (best is null || PositionOrder.Beats(dm, null, best.Node, best.Channel))) best = new ChannelPosition(dm, null);
        return best;
    }

    /// <summary>
    /// The DM with <paramref name="nodeNum"/> is gone (deleted, or its request denied): the position it shared goes with it, from
    /// the map, the node's card and the saved database. The node's positions on channels stay; when the DM's report was its
    /// overall position, the newest channel report takes that place. False when it had shared none.
    /// </summary>
    public bool ForgetDmPosition(uint nodeNum)
    {
        if (!DropDmPosition(nodeNum)) return false;
        DmPositionsForgotten();
        return true;
    }

    /// <summary>Every DM is gone: <see cref="ForgetDmPosition"/> for every node. Returns how many had shared one.</summary>
    public int ForgetDmPositions()
    {
        var gone = _dmNodes.Keys.Count(DropDmPosition);
        if (gone > 0) DmPositionsForgotten();
        return gone;
    }

    private bool DropDmPosition(uint nodeNum)
    {
        if (!_dmNodes.TryRemove(nodeNum, out var dm)) return false;
        if (_nodes.TryGetValue(nodeNum, out var overall) && overall.Timestamp == dm.Timestamp && overall.Latitude == dm.Latitude && overall.Longitude == dm.Longitude)
        {
            if (BestReport(nodeNum, withDm: false) is { } left) { _nodes[nodeNum] = WithKnownName(left.Node); _overallFrom[nodeNum] = left.Channel; }
            else { _nodes.TryRemove(nodeNum, out _); _overallFrom.TryRemove(nodeNum, out _); }
        }
        return true;
    }

    private void DmPositionsForgotten()
    {
        Interlocked.Increment(ref _changes);
        _ = SaveNowAsync(); // saved at once, as a removal is: a reload must not bring the pin back
        OnNodesUpdated?.Invoke();
    }

    public List<NodeStateModel> GetNodes() => _nodes.Values.ToList();

    /// <summary>
    /// The main map's pins: each node's newest position report among <paramref name="channels"/> (whichever is newest, precise
    /// or coarse), with the channel it came on. Read-only; our own node is not special here (the map draws our pin from
    /// <see cref="OwnLocation"/> and leaves our node out).
    /// </summary>
    public List<ChannelPosition> GetNodesOnChannels(IReadOnlyCollection<string> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var wanted = channels.ToHashSet(StringComparer.Ordinal);
        return MapNodeMerge.Newest(_channelNodes
            .Where(e => wanted.Contains(e.Key.Channel))
            .Select(e => new ChannelPosition(WithKnownName(e.Value), e.Key.Channel))
            .Concat(_dmNodes.Select(e => new ChannelPosition(WithKnownName(e.Value), null)))); // DM positions: whatever is checked
    }

    /// <summary>
    /// The channel the main map would show <paramref name="nodeNum"/> from with every one of <paramref name="channels"/> checked:
    /// the one of its newest position among them. Null when it has none, so it cannot have a pin.
    /// </summary>
    public string? GetPinChannel(uint nodeNum, IEnumerable<string> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        NodeStateModel? best = null;
        string? on = null;
        foreach (var ch in channels)
            if (_channelNodes.TryGetValue((nodeNum, ch), out var model) && (best is null || PositionOrder.Beats(model, ch, best, on))) (best, on) = (model, ch);
        return on;
    }

    /// <summary>
    /// Like <see cref="GetPinChannel"/> but a DM position competes too (the map lists it whatever is checked): where the map
    /// would show <paramref name="nodeNum"/> from, a channel or a DM, by the map's own order (<see cref="PositionOrder"/>).
    /// Null when it has no position to show.
    /// </summary>
    public PositionSource? GetPinSource(uint nodeNum, IEnumerable<string> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var best = GetPinChannel(nodeNum, channels);
        if (_dmNodes.TryGetValue(nodeNum, out var dm) && (best is null || PositionOrder.Beats(dm, null, _channelNodes[(nodeNum, best)], best))) return new PositionSource(null);
        return best is null ? null : new PositionSource(best);
    }

    /// <summary>
    /// The position <paramref name="nodeNum"/> has from a DM, when that is its newest report (<see cref="PositionOrder"/>); null
    /// when it has none or a channel report is newer. For our own node it is the place we last shared in a DM.
    /// </summary>
    public NodeStateModel? GetSharedPosition(uint nodeNum)
        => _dmNodes.ContainsKey(nodeNum) && BestReport(nodeNum) is { InDm: true } best ? WithKnownName(best.Node) : null; // no DM position: no look at the channels

    /// <summary>Where each node's newest position came from (a channel or a DM), in one pass (for lists); a node without a position is not in it.</summary>
    public IReadOnlyDictionary<uint, PositionSource> GetPositionSources()
    {
        var best = new Dictionary<uint, (NodeStateModel Node, string? Channel)>();
        foreach (var ((node, ch), model) in _channelNodes)
            if (!best.TryGetValue(node, out var cur) || PositionOrder.Beats(model, ch, cur.Node, cur.Channel)) best[node] = (model, ch);
        foreach (var (node, model) in _dmNodes)
            if (!best.TryGetValue(node, out var cur) || PositionOrder.Beats(model, null, cur.Node, cur.Channel)) best[node] = (model, null);
        return best.ToDictionary(e => e.Key, e => new PositionSource(e.Value.Channel));
    }

    /// <summary>
    /// The channel to send requests to <paramref name="nodeNum"/> on: the one its latest NODEINFO arrived on, else the one we
    /// last heard it on; null when neither is known. It may name a channel that has since been removed.
    /// </summary>
    public string? GetRecordedChannel(uint nodeNum)
        => _infoChannels.TryGetValue(nodeNum, out var info) ? info.Channel
            : _heardChannels.TryGetValue(nodeNum, out var heard) ? heard.Channel : null;

    /// <summary>The channels the node was heard on, by name: what we send to everybody there reaches it. It may name one that has since been removed.</summary>
    public IReadOnlyList<string> GetHeardOn(uint nodeNum) => _heardOn.GetValueOrDefault(nodeNum) ?? [];

    /// <summary>The channel is gone, or is another one under the same name: nobody was heard on it.</summary>
    public void ForgetHeardOn(string channel)
    {
        foreach (var (node, on) in _heardOn)
            if (on.Contains(channel) && _heardOn.TryUpdate(node, on.Where(c => c != channel).ToArray(), on)) MarkDirty();
    }

    private bool NoteHeardOn(uint node, string channel)
    {
        var added = false;
        _heardOn.AddOrUpdate(node, _ => { added = true; return [channel]; },
            (_, on) => { added = !on.Contains(channel); return added ? [.. on, channel] : on; });
        return added;
    }

    /// <summary>
    /// Notes that a packet from <paramref name="node"/> arrived on <paramref name="channel"/> (the fallback until its NODEINFO
    /// says better). The newest packet wins, so replayed history cannot move it back. Raises no event (it comes with every packet).
    /// </summary>
    public void NoteHeardOn(uint node, string channel, DateTime atUtc, DateTime? relayTimeUtc = null)
    {
        if (string.IsNullOrEmpty(channel) || Suppressed(node, relayTimeUtc)) return;
        if (NoteHeardOn(node, channel) | Newest(_heardChannels, node, new ChannelStamp(channel, atUtc))) MarkDirty();
    }

    /// <summary>Records the channel a node's NODEINFO arrived on; the newest NODEINFO (by its own time) wins, like the name.</summary>
    private void NoteInfoChannel(uint node, string channel, DateTime atUtc)
    {
        if (NoteHeardOn(node, channel) | Newest(_infoChannels, node, new ChannelStamp(channel, atUtc))) MarkDirty();
    }

    /// <summary>Stores <paramref name="stamp"/> unless the node has a newer one. True when the recorded channel name changed.</summary>
    private static bool Newest(ConcurrentDictionary<uint, ChannelStamp> map, uint node, ChannelStamp stamp)
    {
        var changed = false;
        map.AddOrUpdate(node, _ => { changed = true; return stamp; },
            (_, cur) =>
            {
                if (stamp.AtUtc < cur.AtUtc) { changed = false; return cur; }
                changed = cur.Channel != stamp.Channel;
                return stamp;
            });
        return changed;
    }

    private NodeStateModel WithKnownName(NodeStateModel n)
        => _users.TryGetValue(n.Id, out var u) && !string.IsNullOrWhiteSpace(u.LongName) && n.Name != u.LongName ? n with { Name = u.LongName } : n;

    /// <summary>Replaces everything <paramref name="from"/> last reported hearing (a NEIGHBORINFO packet is a full list).</summary>
    public void UpdateNeighbors(uint from, IReadOnlyCollection<NodeLink> links, DateTime? receivedUtc = null, DateTime? relayTimeUtc = null)
    {
        ArgumentNullException.ThrowIfNull(links);
        if (Suppressed(from, relayTimeUtc)) return;
        var stamp = receivedUtc ?? (links.Count > 0 ? links.Max(l => l.ReceivedUtc) : DateTime.UtcNow);
        // History can arrive newest first: an older report never replaces a newer one (atomic LWW on the stamp).
        var applied = false;
        _linkStamps.AddOrUpdate(from,
            _ => { applied = true; return stamp; },
            (_, existing) => { applied = stamp >= existing; return applied ? stamp : existing; });
        if (!applied) return;
        _links[from] = links.Where(l => l.From == from && l.To != from).ToArray();
        OnNodesUpdated?.Invoke();
    }

    public IReadOnlyList<NodeLink> GetLinks() => _links.Values.SelectMany(l => l).ToList();

    /// <summary>
    /// Adds or replaces a waypoint by id. A waypoint whose expiry has passed (how Meshtastic deletes them)
    /// removes it instead.
    /// </summary>
    public void UpdateWaypoint(MeshWaypoint waypoint, DateTime? nowUtc = null, DateTime? relayTimeUtc = null)
    {
        ArgumentNullException.ThrowIfNull(waypoint);
        if (waypoint.From != 0 && Suppressed(waypoint.From, relayTimeUtc)) return;
        var now = nowUtc ?? DateTime.UtcNow;
        var ends = waypoint.ExpiresUtc is { } exp && exp <= now;
        if (!ends && !GeoPoint.IsValid(waypoint.Latitude, waypoint.Longitude)) return;
        // Newest report per id wins whatever order they arrive in; a deletion is remembered so an older create
        // replayed after it cannot bring the waypoint back.
        var applied = false;
        _waypointStamps.AddOrUpdate(waypoint.Id,
            _ => { applied = true; return waypoint.ReceivedUtc; },
            (_, seen) => { applied = waypoint.ReceivedUtc >= seen; return applied ? waypoint.ReceivedUtc : seen; });
        if (!applied) return;
        if (ends) _waypoints.TryRemove(waypoint.Id, out _);
        else _waypoints[waypoint.Id] = waypoint;
        MakeRoomForWaypoints();
        MarkDirty();
        OnNodesUpdated?.Invoke();
    }

    // Over the cap the oldest waypoint of whoever made the most goes, so a flood pushes out itself.
    private void MakeRoomForWaypoints()
    {
        while (_waypoints.Count > MaxWaypoints)
        {
            var oldest = _waypoints.Values.GroupBy(w => w.From).MaxBy(g => g.Count())!.MinBy(w => w.ReceivedUtc)!;
            _waypoints.TryRemove(oldest.Id, out _);
        }
        if (_waypointStamps.Count <= 4 * MaxWaypoints) return;
        foreach (var gone in _waypointStamps.Where(s => !_waypoints.ContainsKey(s.Key)).OrderBy(s => s.Value).Take(MaxWaypoints)) _waypointStamps.TryRemove(gone.Key, out _);
    }

    /// <summary>
    /// The stamp for a change we make locally: just after the newest report we have for this id (or the earliest
    /// possible one for a new waypoint). Our change replaces the version it was made from, but never outranks a
    /// newer report from the mesh because of a fast browser clock (we never compare our clock with the relay's).
    /// </summary>
    public DateTime LocalWaypointStamp(uint id) => _waypointStamps.TryGetValue(id, out var seen) ? seen.AddTicks(1) : DateTime.UnixEpoch;

    /// <summary>The stored waypoint with this id (expired or not), or null.</summary>
    public MeshWaypoint? GetWaypoint(uint id) => _waypoints.TryGetValue(id, out var w) ? w : null;

    /// <summary>Waypoints that have not expired.</summary>
    public IReadOnlyList<MeshWaypoint> GetWaypoints(DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        return _waypoints.Values.Where(w => w.ExpiresUtc is null || w.ExpiresUtc > now).ToList();
    }

    /// <summary>
    /// Records a node's NODEINFO. The name side is last-write-wins on <see cref="MeshUser.LastSeenUtc"/> (history can arrive
    /// newest first). The key side follows the relay-time rule (<see cref="ApplyKey"/>), whatever the order. A user's
    /// <see cref="MeshUser.PublicKey"/> is always the recorded key, never the offered one. A node seen under both an old
    /// number and its firmware 2.8 number (<c>crc32(key)</c>) is shown once, under the new one (<see cref="AcceptsPresentation"/>).
    /// </summary>
    /// <param name="channel">The channel the NODEINFO arrived on (null: a direct message, or unknown); recorded as the node's request channel.</param>
    public void UpdateUser(MeshUser user, DateTime? relayTimeUtc = null, string? channel = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        // A radio never sends a longer name (its firmware could not store it), so nothing real is cut.
        user = user with { LongName = Utf8Text.CutLine(user.LongName, MeshIdentityService.MaxLongNameBytes), ShortName = Utf8Text.CutLine(user.ShortName, MeshIdentityService.MaxShortNameBytes) };
        var t = ToMs(relayTimeUtc ?? RelayNow());
        bool accepted, applied = false, keyChanged = false, retired = false;
        lock (_db)
        {
            if (_removed.TryGetValue(user.NodeNum, out var floor) && t <= floor) return;
            var key = user.PublicKey is { Length: 32 } k ? k : null;
            accepted = AcceptsPresentation(user.NodeNum, key, out retired);
            if (!accepted)
            {
                // An old number of a renumbered node: ignored; only the record it may have replaced changed.
                if (!retired) return;
            }
            else
            {
                if (key is not null)
                {
                    keyChanged = ApplyKey(user.NodeNum, key, t);
                    retired = RetireOldNumbers(user.NodeNum, key);
                }
                var recorded = _keys.GetValueOrDefault(user.NodeNum)?.Key;
                var incoming = user with { PublicKey = recorded };
                _users.AddOrUpdate(user.NodeNum,
                    _ => { applied = true; return incoming; },
                    (_, current) =>
                    {
                        applied = incoming.LastSeenUtc >= current.LastSeenUtc;
                        return applied ? incoming : current with { PublicKey = recorded };
                    });
                if (applied) _sealedNamesAt.Remove(user.NodeNum);
            }
        }
        if (accepted) Heard(user.NodeNum, user.LastSeenUtc);
        if (accepted && channel is not null) NoteInfoChannel(user.NodeNum, channel, user.LastSeenUtc);
        MarkDirty();
        if (!applied && !keyChanged && !retired) return;
        if (applied && !string.IsNullOrWhiteSpace(user.LongName))
        {
            while (_nodes.TryGetValue(user.NodeNum, out var existing) && existing.Name != user.LongName)
            {
                if (_nodes.TryUpdate(user.NodeNum, existing with { Name = user.LongName }, existing)) break;
            }
        }
        OnNodesUpdated?.Invoke();
    }

    /// <summary>
    /// The key rule: a node's key is the earliest key the relay saw for it since it was last removed; any other key is
    /// offered (a mismatch). Arrival order does not matter, because keys are compared by relay time. Call under <c>_db</c>.
    /// Returns whether the recorded or offered key changed.
    /// </summary>
    private bool ApplyKey(uint node, byte[] key, long t)
    {
        _keys.TryGetValue(node, out var s);
        if (s?.Key is not { } recorded)
        {
            // No key yet: take it (and an offered key equal to it is no longer a mismatch).
            _keys[node] = new KeyState(key, t, s?.Offered is { } o && o.AsSpan().SequenceEqual(key) ? null : s?.Offered, s?.OfferedAtMs ?? 0);
            return true;
        }
        if (recorded.AsSpan().SequenceEqual(key))
        {
            if (t >= s.KeyAtMs) return false;
            _keys[node] = s with { KeyAtMs = t };
            return true;
        }
        if (t < s.KeyAtMs)
        {
            // Seen earlier than the key we hold: it becomes the key, and the previous key is now the odd one out.
            // Keep whichever of the old key and an already offered key was seen last.
            var (off, offAt) = s.Offered is { } prior && s.OfferedAtMs > s.KeyAtMs ? (prior, s.OfferedAtMs) : (recorded, s.KeyAtMs);
            _keys[node] = new KeyState(key, t, off, offAt);
            _webSince.Remove(node);
            _logger.LogWarning("An earlier public key was seen for {Node}; it is now the recorded key.", $"!{node:x8}");
            return true;
        }
        // A later, different key: offered only.
        if (s.Offered is { } cur && cur.AsSpan().SequenceEqual(key))
        {
            if (t <= s.OfferedAtMs) return false;
            _keys[node] = s with { OfferedAtMs = t };
            return true;
        }
        if (s.Offered is not null && s.OfferedAtMs > t) return false; // keep the latest offered by time
        _keys[node] = s with { Offered = key, OfferedAtMs = t };
        _logger.LogWarning("Public key mismatch for {Node}: keeping the key recorded first.", $"!{node:x8}");
        return true;
    }

    // ---- Seen on the web app (docs/direct-delivery-plan.md, Client) ----

    /// <summary>The relay time at which the person was first seen on the web app (the earliest known), or null when never.</summary>
    public long? GetWebSinceMs(uint node)
    {
        lock (_db) return _webSince.TryGetValue(node, out var ms) ? ms : null;
    }

    /// <summary>
    /// A live packet from <paramref name="node"/> arrived with <c>relay-src: web-proven</c> and <c>relay-key</c>
    /// <paramref name="relayKey"/>. It counts only when that is the key on record. True when this is the first time the person
    /// is seen on the web app; an earlier time than the known one is kept but is not "first".
    /// </summary>
    public bool NoteLiveWebProven(uint node, ReadOnlySpan<byte> relayKey, long relayMs) => NoteWeb(node, relayKey, relayMs);

    /// <summary>
    /// A contact link shows the person on the web app, with <paramref name="key"/>, and so does what another device of ours wrote or
    /// confirmed to them on <c>web/</c>: the same check and result as <see cref="NoteLiveWebProven"/>. It says nothing about when they
    /// were heard: that is <see cref="NoteHeardOnWeb"/>.
    /// </summary>
    public bool NoteSeenOnWeb(uint node, ReadOnlySpan<byte> key, long relayMs) => NoteWeb(node, key, relayMs);

    /// <summary>
    /// Something the person's web app sent arrived, live or from history: they are seen on the web app (<see cref="NoteSeenOnWeb"/>)
    /// and were heard then, as with a packet on the mesh. Another key than the one on record counts for nothing.
    /// </summary>
    public void NoteHeardOnWeb(uint node, ReadOnlySpan<byte> key, long relayMs)
    {
        lock (_db)
            if (!_keys.TryGetValue(node, out var s) || s.Key is not { } recorded || !key.SequenceEqual(recorded)) return;
        var news = Heard(node, FromMs(relayMs));
        if (!NoteWeb(node, key, relayMs) && news) OnNodesUpdated?.Invoke(); // (the first time raises it already)
    }

    private bool NoteWeb(uint node, ReadOnlySpan<byte> key, long relayMs)
    {
        bool first, changed;
        lock (_db)
        {
            if (key.Length != 32 || !_keys.TryGetValue(node, out var s) || s.Key is not { } recorded || !recorded.AsSpan().SequenceEqual(key)) return false;
            first = !_webSince.TryGetValue(node, out var known);
            changed = first || relayMs < known;
            if (changed) _webSince[node] = relayMs;
        }
        if (!changed) return false;
        MarkDirty();
        if (first) OnNodesUpdated?.Invoke();
        return first;
    }

    /// <summary>
    /// Takes the key and names of a contact (an approved Direct message or a contact link) where none are on record: a key
    /// with no key on record becomes the key, names with no names on record become the names (any NODEINFO replaces them,
    /// as the record is marked older than any, and so does any sealed name). Names are cut to the app's limits. A key that differs from the one on record
    /// is offered (today's mismatch) and the result is false. True when the key is now the one on record.
    /// </summary>
    public bool RecordContact(uint node, byte[] key, string? longName, string? shortName, long relayMs)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32 || !MeshNodeNumber.IsUsable(node)) return false;
        bool recorded, changed = false;
        lock (_db)
        {
            // An explicit act of the user revives a removed node; the contact counts as after the removal.
            var t = _removed.TryGetValue(node, out var floor) ? Math.Max(relayMs, floor + 1) : relayMs;
            _keys.TryGetValue(node, out var s);
            if (s?.Key is { } held && !held.AsSpan().SequenceEqual(key))
            {
                changed = Offer(node, key, t);
                recorded = false;
            }
            else
            {
                recorded = true;
                if (s?.Key is null)
                {
                    _keys[node] = new KeyState(key, t, s?.Offered is { } o && o.AsSpan().SequenceEqual(key) ? null : s?.Offered, s?.OfferedAtMs ?? 0);
                    changed = true;
                }
                // GetPublicKey reads the user record, so the key goes there too, whatever names are or are not on record.
                var cutLong = Utf8Text.CutLine(longName, MeshIdentityService.MaxLongNameBytes);
                var cutShort = Utf8Text.CutLine(shortName, MeshIdentityService.MaxShortNameBytes);
                _users.TryGetValue(node, out var user);
                var named = user is not null && (user.LongName.Length > 0 || user.ShortName.Length > 0);
                var updated = user is null
                    // default(DateTime): older than any NODEINFO, so the first one replaces these names, and it is no "last heard".
                    ? new MeshUser(node, cutLong, cutShort, key, "", default)
                    : named ? user with { PublicKey = key } : user with { LongName = cutLong, ShortName = cutShort, PublicKey = key };
                if (user is null || !key.AsSpan().SequenceEqual(user.PublicKey) || updated.LongName != user.LongName || updated.ShortName != user.ShortName)
                {
                    _users[node] = updated;
                    changed = true;
                }
            }
        }
        if (changed) { MarkDirty(); OnNodesUpdated?.Invoke(); }
        return recorded;
    }

    /// <summary>
    /// The names somebody sent sealed on <c>web/</c>, in a message or a Direct channel, at relay time <paramref name="relayMs"/>, under
    /// <paramref name="key"/>. Nothing announces them on the mesh, so newer ones replace older ones, whatever order they arrive in; a
    /// NODEINFO wins over both. Ignored: names under another key than the one on record, and empty ones.
    /// </summary>
    public void NoteSealedNames(uint node, ReadOnlySpan<byte> key, string? longName, string? shortName, long relayMs)
    {
        var (cutLong, cutShort) = (Utf8Text.CutLine(longName, MeshIdentityService.MaxLongNameBytes), Utf8Text.CutLine(shortName, MeshIdentityService.MaxShortNameBytes));
        if (cutLong.Length == 0 && cutShort.Length == 0) return;
        lock (_db)
        {
            if (!_users.TryGetValue(node, out var user) || user.PublicKey is null || !key.SequenceEqual(user.PublicKey)) return;
            var announced = user.LastSeenUtc != default && (user.LongName.Length > 0 || user.ShortName.Length > 0);
            if (announced || (_sealedNamesAt.TryGetValue(node, out var at) && at > relayMs)) return;
            _sealedNamesAt[node] = relayMs;
            if (user.LongName == cutLong && user.ShortName == cutShort) return;
            _users[node] = user with { LongName = cutLong, ShortName = cutShort };
        }
        MarkDirty();
        OnNodesUpdated?.Invoke();
    }

    /// <summary>
    /// Somebody wrote in a Direct channel under <paramref name="key"/>, which the relay had proven: the key is recorded where none is,
    /// their names are taken (<see cref="NoteSealedNames"/>) and they are seen on the web app. False when another key is on record: it
    /// is offered as a mismatch, and what they wrote is to be dropped. Something from before the user removed the node changes nothing.
    /// </summary>
    public bool RecordMember(uint node, byte[] key, string longName, string shortName, long relayMs)
    {
        if (Suppressed(node, FromMs(relayMs))) return true;
        if (!RecordContact(node, key, null, null, relayMs)) return false;
        NoteSealedNames(node, key, longName, shortName, relayMs);
        NoteHeardOnWeb(node, key, relayMs);
        return true;
    }

    /// <summary>
    /// A Direct message came with <paramref name="key"/>, which differs from the key on record: it is offered, so the
    /// mismatch shows as today's. False (and nothing changes) when there is no key on record or it is the same.
    /// </summary>
    public bool NoteOfferedKey(uint node, byte[] key, long relayMs)
    {
        ArgumentNullException.ThrowIfNull(key);
        bool differs;
        lock (_db)
        {
            differs = key.Length == 32 && _keys.TryGetValue(node, out var s) && s.Key is { } held && !held.AsSpan().SequenceEqual(key);
            if (differs) Offer(node, key, relayMs);
        }
        if (!differs) return false;
        MarkDirty();
        OnNodesUpdated?.Invoke();
        return true;
    }

    /// <summary>Records <paramref name="key"/> as the offered (mismatching) one, the latest by time. Call under <c>_db</c>; the node has a key.</summary>
    private bool Offer(uint node, byte[] key, long t)
    {
        var s = _keys[node];
        if (s.Offered is { } cur && cur.AsSpan().SequenceEqual(key))
        {
            if (t <= s.OfferedAtMs) return false;
            _keys[node] = s with { OfferedAtMs = t };
            return true;
        }
        if (s.Offered is not null && s.OfferedAtMs > t) return false;
        _keys[node] = s with { Offered = key, OfferedAtMs = t };
        _logger.LogWarning("Public key mismatch for {Node}: keeping the key recorded first.", $"!{node:x8}");
        return true;
    }

    public MeshUser? GetUser(uint nodeNum) => _users.TryGetValue(nodeNum, out var u) ? u : null;

    /// <summary>Stores device metrics; an older report (history arrives in any order) never replaces a newer one.</summary>
    public void UpdateTelemetry(NodeTelemetry telemetry, DateTime? relayTimeUtc = null)
    {
        ArgumentNullException.ThrowIfNull(telemetry);
        if (Suppressed(telemetry.NodeNum, relayTimeUtc)) return;
        var stored = _telemetry.AddOrUpdate(telemetry.NodeNum, telemetry,
            (_, current) => telemetry.ReceivedUtc >= current.ReceivedUtc ? telemetry : current);
        Heard(telemetry.NodeNum, telemetry.ReceivedUtc);
        if (ReferenceEquals(stored, telemetry)) OnNodesUpdated?.Invoke();
    }

    public NodeTelemetry? GetTelemetry(uint nodeNum) => _telemetry.TryGetValue(nodeNum, out var t) ? t : null;

    /// <summary>
    /// Records the hop count of a node's packet (newest packet wins). Does not raise <see cref="OnNodesUpdated"/>: it comes
    /// with every packet, and the packet's own handler raises it when something visible changed.
    /// </summary>
    public void UpdateHops(NodeHops hops, DateTime? relayTimeUtc = null)
    {
        ArgumentNullException.ThrowIfNull(hops);
        if (Suppressed(hops.NodeNum, relayTimeUtc)) return;
        _hops.AddOrUpdate(hops.NodeNum, hops, (_, current) => hops.ReceivedUtc >= current.ReceivedUtc ? hops : current);
        Heard(hops.NodeNum, hops.ReceivedUtc);
    }

    public NodeHops? GetHops(uint nodeNum) => _hops.TryGetValue(nodeNum, out var h) ? h : null;

    public IReadOnlyList<MeshUser> GetUsers() => _users.Values.ToList();

    /// <summary>The recorded public key (the earliest the relay saw for the node), or null. DMs and the admin key check use it.</summary>
    public byte[]? GetPublicKey(uint nodeNum) => _users.TryGetValue(nodeNum, out var u) ? u.PublicKey : null;

    /// <summary>
    /// The key to decrypt a DM from <paramref name="nodeNum"/> with: its recorded key, or for an old number of a node now
    /// under its firmware 2.8 number, the key that old number announced (same device), so its DMs in history still open,
    /// after a reload too (that key is saved; whether the number is hidden is not).
    /// </summary>
    public byte[]? GetSenderKey(uint nodeNum)
    {
        if (GetPublicKey(nodeNum) is { } key) return key;
        lock (_db) return _retiredKeys.TryGetValue(nodeNum, out var retired) ? retired : null;
    }

    /// <summary>True when a different key than the recorded one was seen for the node (Android's "Public key mismatch").</summary>
    public bool HasKeyMismatch(uint nodeNum)
    {
        lock (_db) return _keys.TryGetValue(nodeNum, out var s) && s.Offered is not null;
    }

    /// <summary>The mismatching key (the latest different one seen), for display; null when there is no mismatch.</summary>
    public byte[]? GetOfferedKey(uint nodeNum)
    {
        lock (_db) return _keys.TryGetValue(nodeNum, out var s) ? s.Offered : null;
    }

    public string DisplayName(uint nodeNum)
        => _users.TryGetValue(nodeNum, out var u) && !string.IsNullOrWhiteSpace(u.LongName)
            ? u.LongName
            : MeshPacketCodec.FormatNodeId(nodeNum);

    /// <summary>When anything was last heard from the node, on the mesh or Direct from its web app (rx time as the router sees it), or null.</summary>
    public DateTime? GetLastHeard(uint nodeNum)
    {
        DateTime? best = _heard.TryGetValue(nodeNum, out var h) ? h.Newest : null;
        if (_users.TryGetValue(nodeNum, out var u) && u.LastSeenUtc != default && (best is null || u.LastSeenUtc > best)) best = u.LastSeenUtc;
        if (_nodes.TryGetValue(nodeNum, out var p) && p.LastSeen != default && (best is null || p.LastSeen > best)) best = p.LastSeen;
        return best;
    }

    // ---- Removing nodes ----

    /// <summary>
    /// Forgets a node: its key, name, position, telemetry and waypoints go, and everything the relay saw for it up to now is
    /// ignored from here on (the node returns only from newer packets). The record stays, holding that removal time.
    /// Chat is never touched.
    /// </summary>
    public void RemoveNode(uint nodeNum) => RemoveNodes([nodeNum]);

    /// <summary>The nodes "Clean node database" would remove: not heard for <paramref name="olderThanDays"/> days (at least 7), optionally only those without a name. <paramref name="keep"/> (our own node) and the nodes the user has a conversation with (<see cref="Contacts"/>) are never listed.</summary>
    public IReadOnlyList<uint> FindCleanable(int olderThanDays, bool onlyUnknown, uint? keep = null)
    {
        var cutoff = RelayNow().AddDays(-Math.Max(MinCleanDays, olderThanDays));
        var ids = new HashSet<uint>(_users.Keys);
        ids.UnionWith(_nodes.Keys);
        ids.ExceptWith(Contacts() ?? ids);
        return ids.Where(id => id != keep
                && (GetLastHeard(id) is not { } heard || heard < cutoff)
                && (!onlyUnknown || !IsNamed(id)))
            .OrderBy(id => id).ToList();
    }

    private bool IsNamed(uint id)
        => _users.TryGetValue(id, out var u) && (!string.IsNullOrWhiteSpace(u.LongName) || !string.IsNullOrWhiteSpace(u.ShortName));

    /// <summary>Removes what <see cref="FindCleanable"/> lists, each as <see cref="RemoveNode"/> does. Returns how many.</summary>
    public int CleanNodes(int olderThanDays, bool onlyUnknown, uint? keep = null)
        => RemoveNodes(FindCleanable(olderThanDays, onlyUnknown, keep));

    /// <summary>Every node the database holds (named, positioned or only a removal record).</summary>
    public IReadOnlyList<uint> AllNodes(uint? keep = null)
    {
        var ids = new HashSet<uint>(_users.Keys);
        ids.UnionWith(_nodes.Keys);
        ids.UnionWith(_dmNodes.Keys);
        ids.UnionWith(_channelNodes.Keys.Select(k => k.Node));
        lock (_db) { ids.UnionWith(_keys.Keys); }
        if (keep is { } me) ids.Remove(me);
        return ids.ToList();
    }

    /// <summary>"Reset node database": removes every node (as <see cref="RemoveNode"/>) except <paramref name="keep"/> (our own). Returns how many.</summary>
    public int ResetNodes(uint? keep = null) => RemoveNodes(AllNodes(keep));

    private int RemoveNodes(IReadOnlyCollection<uint> nodes)
    {
        if (nodes.Count == 0) return 0;
        var now = ToMs(RelayNow());
        lock (_db)
        {
            foreach (var n in nodes)
            {
                _removed[n] = Math.Max(now, _removed.GetValueOrDefault(n));
                DropData(n);
            }
        }
        Interlocked.Increment(ref _changes);
        _ = SaveNowAsync(); // a removal is saved at once, not after the throttle
        OnNodesUpdated?.Invoke();
        return nodes.Count;
    }

    /// <summary>Drops everything held for a node except its removal floor. Call under <c>_db</c>.</summary>
    private void DropData(uint n)
    {
        _keys.Remove(n);
        _webSince.Remove(n);
        _sealedNamesAt.Remove(n);
        _retiredKeys.Remove(n);
        _users.TryRemove(n, out _);
        _nodes.TryRemove(n, out _);
        _overallFrom.TryRemove(n, out _);
        foreach (var k in _channelNodes.Keys.Where(k => k.Node == n).ToList()) _channelNodes.TryRemove(k, out _);
        _dmNodes.TryRemove(n, out _);
        _telemetry.TryRemove(n, out _);
        _hops.TryRemove(n, out _);
        _links.TryRemove(n, out _);
        _linkStamps.TryRemove(n, out _);
        _heard.TryRemove(n, out _);
        _infoChannels.TryRemove(n, out _);
        _heardChannels.TryRemove(n, out _);
        _heardOn.TryRemove(n, out _);
        foreach (var w in _waypoints.Values.Where(w => w.From == n).ToList()) _waypoints.TryRemove(w.Id, out _);
    }

    // ---- Saved database ----

    internal sealed class DbFile
    {
        public int Version { get; set; }
        public List<DbNode> Nodes { get; set; } = new();
        public List<DbWaypoint> Waypoints { get; set; } = new();
    }

    // Records: a save compares them to see which nodes changed (SameNode).
    internal sealed record DbNode
    {
        public uint Num { get; set; }
        public string? LongName { get; set; }
        public string? ShortName { get; set; }
        public string? HwModel { get; set; }
        public string? Role { get; set; }
        public long? UserAtMs { get; set; }   // the NODEINFO's own time (name LWW)
        public long? SealedNamesAtMs { get; set; }   // the names came sealed on web/, at this relay time
        public long? HeardMs { get; set; }
        public byte[]? Key { get; set; }
        public long? KeyAtMs { get; set; }
        public byte[]? OfferedKey { get; set; }
        public long? OfferedAtMs { get; set; }
        public long? RemovedAtMs { get; set; }
        public long? WebSinceMs { get; set; }   // first seen on the web app; belongs to Key
        public byte[]? RetiredKey { get; set; } // an old (firmware 2.8 renumbered) number's key, only to decrypt its DMs
        public string? InfoChannel { get; set; }     // the channel its latest NODEINFO arrived on (where requests go)
        public long? InfoChannelAtMs { get; set; }
        public string? HeardChannel { get; set; }    // the channel we last heard it on (until its NODEINFO says better)
        public long? HeardChannelAtMs { get; set; }
        public string[]? HeardOn { get; set; }       // every channel it was heard on
        public List<DbPosition>? Positions { get; set; }
    }

    /// <summary><c>Channel</c> null = the node's newest position from any source.</summary>
    internal sealed record DbPosition
    {
        public string? Channel { get; set; }
        public bool Dm { get; set; }   // came in a DM (Channel is null too); absent in a database saved before positions shared in DMs
        public string? Name { get; set; }
        public double Lat { get; set; }
        public double Lon { get; set; }
        public double Alt { get; set; }
        public int PrecisionBits { get; set; }
        public int Snr { get; set; }
        public int Rssi { get; set; }
        public long SeenMs { get; set; }
        public long TimeMs { get; set; }
        public string? Region { get; set; }
        public string? Gateway { get; set; }
    }

    internal sealed class DbWaypoint
    {
        public uint Id { get; set; }
        public uint From { get; set; }
        public double Lat { get; set; }
        public double Lon { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public int Icon { get; set; }
        public long? ExpiresMs { get; set; }
        public long ReceivedMs { get; set; }
        public uint LockedTo { get; set; }
        public string? Channel { get; set; }
    }

    /// <summary>Loads the saved database once (later calls return the same task). Call before nodes are shown or packets handled.</summary>
    public Task LoadAsync()
    {
        lock (_loadGate) return _loadTask ??= LoadCoreAsync();
    }

    private async Task LoadCoreAsync()
    {
        if (_rows is null) return;
        DbFile file;
        try
        {
            if (await _rows.ReadAsync(StorageKey, DbFields).ConfigureAwait(false) is not { } rows) return;
            file = ReadDb(rows);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The saved node database was unreadable; starting empty");
            return;
        }
        if (file.Version != DbVersion)
        {
            _logger.LogWarning("The saved node database has version {Version} (expected {Expected}); starting empty", file.Version, DbVersion);
            return;
        }

        lock (_db)
        {
            foreach (var n in file.Nodes) ApplySaved(n);
            foreach (var w in file.Waypoints)
            {
                var wp = new MeshWaypoint(w.Id, w.From, w.Lat, w.Lon, w.Name ?? "", w.Description ?? "", w.Icon,
                    w.ExpiresMs is { } e ? FromMs(e) : null, FromMs(w.ReceivedMs), w.LockedTo, w.Channel);
                if (wp.ExpiresUtc is { } exp && exp <= DateTime.UtcNow || !GeoPoint.IsValid(w.Lat, w.Lon)) continue;
                if (_removed.TryGetValue(w.From, out var floor) && ToMs(wp.ReceivedUtc) <= floor) continue;
                _waypointStamps.AddOrUpdate(wp.Id, wp.ReceivedUtc, (_, s) => s > wp.ReceivedUtc ? s : wp.ReceivedUtc);
                _waypoints.AddOrUpdate(wp.Id, wp, (_, cur) => wp.ReceivedUtc > cur.ReceivedUtc ? wp : cur);
            }
        }
        OnNodesUpdated?.Invoke();
    }

    // The saved form (DbFile as JSON) as rows, and below how they are read: the same fields in the same order (SavedRows).
    private const string DbFields = """
        [["n","version"],
         ["a","nodes",[["n","num"],["t","longName"],["t","shortName"],["t","hwModel"],["t","role"],["n","userAtMs"],["n","sealedNamesAtMs"],["n","heardMs"],["t","key"],["n","keyAtMs"],
           ["t","offeredKey"],["n","offeredAtMs"],["n","removedAtMs"],["n","webSinceMs"],["t","retiredKey"],["t","infoChannel"],["n","infoChannelAtMs"],["t","heardChannel"],["n","heardChannelAtMs"],["s","heardOn"],
           ["a","positions",[["t","channel"],["f","dm"],["t","name"],["n","lat"],["n","lon"],["n","alt"],["n","precisionBits"],["n","snr"],["n","rssi"],["n","seenMs"],["n","timeMs"],["t","region"],["t","gateway"]]]]],
         ["a","waypoints",[["n","id"],["n","from"],["n","lat"],["n","lon"],["t","name"],["t","description"],["n","icon"],["n","expiresMs"],["n","receivedMs"],["n","lockedTo"],["t","channel"]]]]
        """;

    // An object initializer runs in the order it is written in, which is the order of the fields.
    private static DbFile ReadDb(SavedRows rows) => new()
    {
        Version = rows.I32(),
        Nodes = rows.Rows(static r => new DbNode
        {
            Num = r.U32(), LongName = r.Text(), ShortName = r.Text(), HwModel = r.Text(), Role = r.Text(), UserAtMs = r.I64OrNull(), SealedNamesAtMs = r.I64OrNull(), HeardMs = r.I64OrNull(),
            Key = r.Bytes(), KeyAtMs = r.I64OrNull(), OfferedKey = r.Bytes(), OfferedAtMs = r.I64OrNull(), RemovedAtMs = r.I64OrNull(), WebSinceMs = r.I64OrNull(), RetiredKey = r.Bytes(),
            InfoChannel = r.Text(), InfoChannelAtMs = r.I64OrNull(), HeardChannel = r.Text(), HeardChannelAtMs = r.I64OrNull(), HeardOn = r.Texts(),
            Positions = r.Rows(static p => new DbPosition
            {
                Channel = p.Text(), Dm = p.Flag(), Name = p.Text(), Lat = p.Number(), Lon = p.Number(), Alt = p.Number(), PrecisionBits = p.I32(),
                Snr = p.I32(), Rssi = p.I32(), SeenMs = p.I64(), TimeMs = p.I64(), Region = p.Text(), Gateway = p.Text(),
            }),
        }) ?? [],
        Waypoints = rows.Rows(static w => new DbWaypoint
        {
            Id = w.U32(), From = w.U32(), Lat = w.Number(), Lon = w.Number(), Name = w.Text(), Description = w.Text(), Icon = w.I32(),
            ExpiresMs = w.I64OrNull(), ReceivedMs = w.I64(), LockedTo = w.U32(), Channel = w.Text(),
        }) ?? [],
    };

    /// <summary>Merges one saved record under what has arrived since start-up (live data is newer: it wins on equal footing). Call under <c>_db</c>.</summary>
    private void ApplySaved(DbNode n)
    {
        if (n.RemovedAtMs is { } r) _removed[n.Num] = Math.Max(r, _removed.GetValueOrDefault(n.Num));
        if (n.Key is { Length: 32 } k && !_keys.ContainsKey(n.Num))
            _keys[n.Num] = new KeyState(k, n.KeyAtMs ?? 0, n.OfferedKey is { Length: 32 } o ? o : null, n.OfferedAtMs ?? 0);
        if (n.RetiredKey is { Length: 32 } rk && !_keys.ContainsKey(n.Num)) _retiredKeys[n.Num] = rk;
        // Only for the key it was seen with: when live data already holds another key, the saved time is not about it.
        if (n.WebSinceMs is { } w && n.Key is { Length: 32 } wk && HoldsKey(n.Num, wk))
            _webSince[n.Num] = _webSince.TryGetValue(n.Num, out var cur) ? Math.Min(cur, w) : w;
        if (n.HeardMs is { } h) _heard.AddOrUpdate(n.Num, new HeardAt(FromMs(h), FromMs(h)), (_, cur) => cur.Newest > FromMs(h) ? cur : new HeardAt(FromMs(h), FromMs(h)));
        if (n.UserAtMs is { } u)
        {
            var user = new MeshUser(n.Num, n.LongName ?? "", n.ShortName ?? "", _keys.GetValueOrDefault(n.Num)?.Key, n.HwModel ?? "", FromMs(u), n.Role ?? "");
            _users.AddOrUpdate(n.Num, user, (_, cur) => user.LastSeenUtc > cur.LastSeenUtc ? user with { PublicKey = cur.PublicKey ?? user.PublicKey } : cur);
            if (n.SealedNamesAtMs is { } sealedAt && ReferenceEquals(_users[n.Num], user)) _sealedNamesAt[n.Num] = sealedAt;
        }
        if (n.InfoChannel is { Length: > 0 } ic)
            Newest(_infoChannels, n.Num, new ChannelStamp(ic, FromMs(n.InfoChannelAtMs ?? 0)));
        if (n.HeardChannel is { Length: > 0 } hc)
            Newest(_heardChannels, n.Num, new ChannelStamp(hc, FromMs(n.HeardChannelAtMs ?? 0)));
        foreach (var on in n.HeardOn ?? []) NoteHeardOn(n.Num, on);
        foreach (var p in n.Positions ?? [])
        {
            if (!GeoPoint.IsValid(p.Lat, p.Lon)) continue;
            var model = new NodeStateModel
            {
                Id = n.Num, Name = p.Name ?? "", Latitude = p.Lat, Longitude = p.Lon, AltitudeMeters = p.Alt,
                PrecisionBits = p.PrecisionBits, Snr = p.Snr, Rssi = p.Rssi, LastSeen = FromMs(p.SeenMs), Timestamp = FromMs(p.TimeMs),
                Region = p.Region ?? "US", GatewayId = p.Gateway ?? "default-gw",
            };
            if (p.Dm)
            {
                _dmNodes.AddOrUpdate(n.Num, model, (_, cur) => model.Timestamp > cur.Timestamp ? model : cur);
                _nodes.AddOrUpdate(n.Num, model, (_, cur) => model.Timestamp > cur.Timestamp ? model : cur);
            }
            else if (p.Channel is null) _nodes.AddOrUpdate(n.Num, model, (_, cur) => model.Timestamp > cur.Timestamp ? model : cur);
            else _channelNodes.AddOrUpdate((n.Num, p.Channel), model, (_, cur) => model.Timestamp > cur.Timestamp ? model : cur);
        }
    }

    /// <summary>Saves now, in one go, and waits for it (tests, removals, page hide). Never throws.</summary>
    public Task SaveNowAsync() => SaveAsync(slices: false);

    /// <summary>
    /// Writes the database. With <paramref name="slices"/> it stops every <see cref="SaveSlice"/> to let the browser work: a
    /// large database takes seconds to write as JSON on a phone, and during a history stream it is saved again and again.
    /// A newer save replaces one that is between slices (it holds everything the older one would have written). Returns
    /// false when it could not be saved. Never throws.
    /// </summary>
    private async Task<bool> SaveAsync(bool slices)
    {
        if (_storage is null) return true;
        await LoadAsync().ConfigureAwait(false); // never overwrite what was saved with a database that has not loaded
        var run = Interlocked.Increment(ref _saveRun);
        try
        {
            var changes = Volatile.Read(ref _changes); // before the content: a change after this is saved next time
            uint[] ids;
            ILookup<uint, (string Channel, NodeStateModel Model)> positions;
            var contacts = Contacts(); // outside the lock: it asks the router
            lock (_db)
            {
                EnforceCap(contacts);
                var all = RecordIds();
                all.UnionWith(_removed.Keys);
                foreach (var gone in _savedNodes.Keys.Where(id => !all.Contains(id)).ToList()) _savedNodes.Remove(gone);
                ids = all.Order().ToArray();
                // Grouped once, not searched per node.
                positions = _channelNodes.ToLookup(p => p.Key.Node, p => (p.Key.Channel, p.Value));
            }
            var nodes = new string[ids.Length];
            var next = 0;
            while (true)
            {
                var started = Stopwatch.GetTimestamp();
                lock (_db)
                {
                    while (next < ids.Length && (!slices || Stopwatch.GetElapsedTime(started) < SaveSlice))
                    {
                        nodes[next] = NodeJson(ids[next], positions[ids[next]]);
                        next++;
                    }
                }
                if (next >= ids.Length) break;
                await YieldToBrowser().ConfigureAwait(false);
                if (run != Volatile.Read(ref _saveRun)) return true;
            }
            // The same document as serializing a DbFile, put together from the parts.
            var json = $"{{\"version\":{DbVersion},\"nodes\":[{string.Join(',', nodes)}],\"waypoints\":{JsonSerializer.Serialize(WaypointsToSave(), Json)}}}";
            await _storage.SetItemAsync(StorageKey, json).ConfigureAwait(false);
            Volatile.Write(ref _savedChanges, changes);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not save the node database"); // still unsaved: the next hide or change tries again
            return false;
        }
    }

    /// <summary>A node's record as JSON, written again only when the node changed since the last save. Call under <c>_db</c>.</summary>
    private string NodeJson(uint id, IEnumerable<(string Channel, NodeStateModel Model)> channelPositions)
    {
        var node = ToDb(id, channelPositions);
        if (_savedNodes.TryGetValue(id, out var saved) && SameNode(saved.Node, node)) return saved.Json;
        var json = JsonSerializer.Serialize(node, Json);
        _savedNodes[id] = (node, json);
        return json;
    }

    // The list is compared by its contents (a record compares it by reference). Keys are compared by reference: the same key
    // in a new array only means writing the node again.
    private static bool SameNode(DbNode a, DbNode b)
        => (a.Positions ?? []).SequenceEqual(b.Positions ?? []) && a with { Positions = null } == b with { Positions = null };

    /// <summary>
    /// Saves now when something is not saved yet (a no-op otherwise), also when a timed save is between slices. The page-hide
    /// hook calls this (<see cref="MessageArchive.AddPageHideFlush"/>), so a page closed within <see cref="SaveDelay"/> of a
    /// change, e.g. during a history stream, does not lose it. Never throws.
    /// </summary>
    public Task FlushAsync() => HasUnsaved ? SaveNowAsync() : Task.CompletedTask;

    private bool HasUnsaved => Volatile.Read(ref _changes) != Volatile.Read(ref _savedChanges);

    /// <summary>Saves after <see cref="SaveDelay"/>: changes in between share one save.</summary>
    private void MarkDirty()
    {
        if (_storage is null) return;
        Interlocked.Increment(ref _changes);
        ScheduleSave();
    }

    private void ScheduleSave()
    {
        if (Interlocked.Exchange(ref _saveScheduled, 1) == 1) return;
        _ = SaveLaterAsync();
    }

    // One timed save at a time: the next delay starts when this one is done, so a slow device is never saving all the time.
    private async Task SaveLaterAsync()
    {
        var saved = false;
        try
        {
            await Task.Delay(SaveDelay).ConfigureAwait(false);
            saved = !HasUnsaved || await SaveAsync(slices: true).ConfigureAwait(false); // a page-hide save may have taken the changes
        }
        finally { Volatile.Write(ref _saveScheduled, 0); }
        if (saved && HasUnsaved) ScheduleSave(); // changed meanwhile; after a failure the next change tries again
    }

    /// <summary>The ids of every node record (removal records are kept apart, see <see cref="MaxRemovals"/>).</summary>
    private HashSet<uint> RecordIds()
    {
        var ids = new HashSet<uint>(_users.Keys);
        ids.UnionWith(_nodes.Keys);
        ids.UnionWith(_dmNodes.Keys);
        ids.UnionWith(_channelNodes.Keys.Select(k => k.Node));
        ids.UnionWith(_keys.Keys);
        ids.UnionWith(_retiredKeys.Keys);
        return ids;
    }

    /// <summary>
    /// Drops the longest-unheard node records beyond <see cref="MaxRecords"/> (a dropped node's removal time stays; never one
    /// of <paramref name="contacts"/>, and none while those are not known), then
    /// the oldest removals beyond <see cref="MaxRemovals"/>. Call under <c>_db</c>.
    /// </summary>
    private void EnforceCap(IReadOnlyCollection<uint>? contacts)
    {
        var ids = RecordIds();
        ids.ExceptWith(contacts ?? ids.ToArray());
        if (ids.Count > MaxRecords)
            foreach (var id in ids.OrderBy(id => GetLastHeard(id) ?? DateTime.MinValue).Take(ids.Count - MaxRecords).ToList())
                DropData(id);
        if (_removed.Count > MaxRemovals)
            foreach (var id in _removed.OrderBy(r => r.Value).Take(_removed.Count - MaxRemovals).Select(r => r.Key).ToList())
                _removed.Remove(id);
    }

    /// <summary>A node's record as saved. Call under <c>_db</c>.</summary>
    private DbNode ToDb(uint id, IEnumerable<(string Channel, NodeStateModel Model)> channelPositions)
    {
        var n = new DbNode { Num = id };
        if (_users.TryGetValue(id, out var u))
        {
            n.LongName = u.LongName; n.ShortName = u.ShortName; n.HwModel = u.HwModel; n.Role = u.Role; n.UserAtMs = ToMs(u.LastSeenUtc);
            if (_sealedNamesAt.TryGetValue(id, out var sealedAt)) n.SealedNamesAtMs = sealedAt;
        }
        if (_heard.TryGetValue(id, out var h)) n.HeardMs = ToMs(h.Newest);
        if (_keys.TryGetValue(id, out var k))
        {
            n.Key = k.Key; n.KeyAtMs = k.KeyAtMs;
            if (k.Offered is not null) { n.OfferedKey = k.Offered; n.OfferedAtMs = k.OfferedAtMs; }
        }
        if (_removed.TryGetValue(id, out var r)) n.RemovedAtMs = r;
        if (_webSince.TryGetValue(id, out var ws)) n.WebSinceMs = ws;
        if (_retiredKeys.TryGetValue(id, out var rk)) n.RetiredKey = rk;
        if (_infoChannels.TryGetValue(id, out var ic)) { n.InfoChannel = ic.Channel; n.InfoChannelAtMs = ToMs(ic.AtUtc); }
        if (_heardChannels.TryGetValue(id, out var hc)) { n.HeardChannel = hc.Channel; n.HeardChannelAtMs = ToMs(hc.AtUtc); }
        if (_heardOn.TryGetValue(id, out var on) && on.Length > 0) n.HeardOn = on;
        var positions = new List<DbPosition>();
        if (_nodes.TryGetValue(id, out var any)) positions.Add(ToDb(any, null));
        if (_dmNodes.TryGetValue(id, out var dm)) positions.Add(ToDb(dm, null) with { Dm = true });
        foreach (var (channel, model) in channelPositions) positions.Add(ToDb(model, channel));
        if (positions.Count > 0) n.Positions = positions;
        return n;
    }

    private List<DbWaypoint> WaypointsToSave()
    {
        var now = DateTime.UtcNow;
        return _waypoints.Values.Where(w => w.ExpiresUtc is null || w.ExpiresUtc > now).Select(w => new DbWaypoint
        {
            Id = w.Id, From = w.From, Lat = w.Latitude, Lon = w.Longitude, Name = w.Name, Description = w.Description, Icon = w.Icon,
            ExpiresMs = w.ExpiresUtc is { } e ? ToMs(e) : null, ReceivedMs = ToMs(w.ReceivedUtc), LockedTo = w.LockedTo, Channel = w.Channel,
        }).ToList();
    }

    private static DbPosition ToDb(NodeStateModel m, string? channel) => new()
    {
        Channel = channel, Name = m.Name, Lat = m.Latitude, Lon = m.Longitude, Alt = m.AltitudeMeters, PrecisionBits = m.PrecisionBits,
        Snr = m.Snr, Rssi = m.Rssi, SeenMs = ToMs(m.LastSeen), TimeMs = ToMs(m.Timestamp), Region = m.Region, Gateway = m.GatewayId,
    };
}
