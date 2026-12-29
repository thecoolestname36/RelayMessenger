using System.Text.Json;
using System.Text.Json.Serialization;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.History;

/// <summary>
/// One hole: relay time <see cref="FromMs"/> (exclusive) to <see cref="ToMs"/> (inclusive; null = open top, fixed to the
/// first page's <c>asOfMs</c>). <see cref="Conversations"/> is fixed when the hole is
/// created (it shrinks when a conversation leaves; <see cref="HoleBook.Connect"/> may merge old holes when there are too many).
/// <see cref="OpenedMs"/>: the relay time it was opened, for an open top: we are connected by then, so later packets arrive live.
/// </summary>
public sealed record HoleState(string Id, long FromMs, long? ToMs, string[] Conversations, long? OpenedMs = null);

/// <summary>
/// The saved form of a <see cref="HoleBook"/> (localStorage <c>history_sync</c>). <see cref="Joined"/>: the conversations whose
/// older history was asked for already (it arrived, or a hole covers it). <see cref="Stamps"/>: by a channel's Direct side, our own stamp for it
/// (<see cref="HistoryStamp"/>), from which on its holes were read. The two are saved in one piece, so they never say different things.
/// </summary>
public sealed record HoleBookSnapshot(string Relay, string Node, long? EpochMs, long? LastHeardMs, long NextHoleId, HoleState[] Holes, string[]? Joined = null,
    Dictionary<string, string>? Stamps = null);

/// <summary>
/// What <see cref="HoleBook.Connect"/> did. <see cref="ConnectHoleId"/> is null when nothing is loaded.
/// <see cref="Joined"/> are the conversations that joined now: every one on a first run, afterwards those added
/// while we were not connected. The caller sets each one's read marker to <see cref="ReadMarkerMs"/> (its older
/// history then arrives already read); null when none joined.
/// </summary>
public sealed record ConnectResult(bool FirstRun, bool EpochChanged, bool ClockWentBack, string? ConnectHoleId, long? ReadMarkerMs, IReadOnlyList<string> Joined);

/// <summary>Scrolling past the saved archive: stream <see cref="Conversation"/> below relay time <see cref="BelowMs"/> (exclusive), first.</summary>
public sealed record ArchiveScroll(string Conversation, long BelowMs);

/// <summary>What to read: a new stream number and the holes in priority order.</summary>
public sealed record StreamRequest(int Stream, HoleSpec[] Holes);

public enum PacketOutcome
{
    Ignored,
    /// <summary>The hole's top moved down.</summary>
    Moved,
    /// <summary>The hole's top moved down to its bottom: nothing left, the hole is gone.</summary>
    HoleClosed,
}

/// <summary>
/// The hole rules of history sync (docs/history-sync-plan.md §3, §4): pure, synchronous and deterministic. No I/O, no
/// MQTT, no clock: every time is relay time (Unix ms) passed in. Not thread safe (the service calls it from one place).
///
/// Model: a hole is <c>(FromMs, ToMs]</c> of relay time for a fixed list of conversations. The device keeps
/// <see cref="LastHeardMs"/> (the newest relay time heard live). Every connect opens a hole from
/// <c>lastHeard - 60 s</c> to "now"; older holes that would repeat it are shortened or dropped (a saved top is kept).
/// A hole's top moves down as its packets are handled: a handled packet at relay time t leaves
/// <c>(From, t - 1]</c>, because relay times are unique integers and pages are strictly newest first. What an older stream
/// still reports is ignored: each stream has its own number.
/// Nothing older than the relay's epoch exists, so holes never reach below <c>epoch - 1</c> (exclusive floor, so a packet
/// stamped exactly at the epoch still counts).
/// </summary>
public sealed class HoleBook
{
    /// <summary>
    /// The most holes kept over a connect. A page that reconnects again and again while hidden (nothing streams then) would
    /// otherwise collect them without end, in storage and in every request. Over it the closest ones are merged, which can
    /// only stream something twice, never skip it.
    /// </summary>
    internal const int MaxHoles = 16;

    /// <summary>The most conversations in one hole: a page request may name no more. A longer list makes several holes.</summary>
    internal const int MaxConversations = ServicesLimits.MaxConversations;

    /// <summary>The connect hole starts this long before the newest relay time heard.</summary>
    internal const long OverlapMs = 60_000;

    private readonly List<HoleState> _holes = new();
    private long _nextHole = 1;
    private int _stream;   // the current one; every earlier number is stale
    private readonly HashSet<string> _streamHoles = new(StringComparer.Ordinal);
    private string? _connectHole;
    private readonly HashSet<string> _joined = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HistoryStamp> _stamps = new(StringComparer.Ordinal);

    public HoleBook(string relay, string node)
    {
        Relay = relay;
        Node = node;
    }

    public string Relay { get; }
    public string Node { get; }

    /// <summary>The relay's epoch as of the last connect (null before the first).</summary>
    public long? EpochMs { get; private set; }

    /// <summary>Newest relay time received while connected; null on a first run.</summary>
    public long? LastHeardMs { get; private set; }

    public IReadOnlyList<HoleState> Holes => _holes;

    /// <summary>Anything left to stream.</summary>
    public bool IsPending => _holes.Count > 0;

    /// <summary>Whether a conversation still has a hole.</summary>
    public bool HasHole(string conversation) => _holes.Any(h => Array.IndexOf(h.Conversations, conversation) >= 0);

    /// <summary>
    /// Relay time up to which this device has everything of a conversation (a cursor for the server): null while nothing was
    /// heard; else the lowest hole bottom naming it, or <see cref="LastHeardMs"/> when no hole does.
    /// </summary>
    public long? HaveUpTo(string conversation)
    {
        if (LastHeardMs is not { } heard) return null;
        var lowest = _holes.Where(h => Array.IndexOf(h.Conversations, conversation) >= 0).Select(h => (long?)h.FromMs).Min();
        return lowest ?? heard;
    }

    /// <summary>Every hole of the current stream is closed.</summary>
    public bool StreamFinished => !_holes.Any(h => _streamHoles.Contains(h.Id));

    // ---- connect ----

    /// <summary>
    /// Every connect (first load, reload, reconnect, wake), after the SUBACK and <c>POST /history/sync</c>. Clips the saved holes
    /// to the relay's epoch, drops conversations that are no longer loaded, opens the connect hole and removes what it
    /// already covers from older holes. A conversation that was not here at the last connect joins: one more hole asks for
    /// what it had before the connect hole. The previous stream is stale: call <see cref="BuildStream"/> next.
    /// <paramref name="nowMs"/> (relay time estimate) is the read marker of those that join, and when the connect hole opened.
    /// </summary>
    public ConnectResult Connect(long relayEpochMs, IEnumerable<string> loadedConversations, long nowMs)
    {
        var loaded = loadedConversations.Distinct(StringComparer.Ordinal).ToList();
        var loadedSet = new HashSet<string>(loaded, StringComparer.Ordinal);
        var floor = Floor(relayEpochMs);
        var firstRun = LastHeardMs is null;
        var epochChanged = EpochMs is not null && EpochMs != relayEpochMs;

        // The relay restarted with its clock behind what we heard: lastHeard would hide everything, so reset it.
        var clockBack = false;
        if (EpochMs != relayEpochMs && LastHeardMs is { } lh0 && relayEpochMs < lh0)
        {
            LastHeardMs = relayEpochMs;
            clockBack = true;
        }
        EpochMs = relayEpochMs;

        // Clip to the epoch and drop conversations that are not loaded any more.
        for (var i = _holes.Count - 1; i >= 0; i--)
        {
            var h = _holes[i];
            var convs = h.Conversations.Where(loadedSet.Contains).ToArray();
            if (convs.Length == 0) { _holes.RemoveAt(i); continue; }
            var from = Math.Max(h.FromMs, floor);
            if (h.ToMs is { } to && to <= from) { _holes.RemoveAt(i); continue; }
            _holes[i] = h with { FromMs = from, Conversations = convs };
        }

        // The connect hole covers (cf, now] for every loaded conversation, so older holes must not repeat it:
        // a hole whose top was never fixed (its first page never came) ends at cf, or where live packets took over if
        // that was earlier, and a hole lying wholly above
        // cf is dropped. A hole with a fixed top that reaches above cf (at most the 60 s overlap, since tops never
        // pass lastHeard) stays as saved, so an interrupted stream resumes exactly at its saved top.
        var cf = LastHeardMs is { } lh ? Math.Max(lh - OverlapMs, floor) : floor;
        for (var i = _holes.Count - 1; i >= 0; i--)
        {
            var h = _holes[i];
            if (h.FromMs >= cf) { _holes.RemoveAt(i); continue; }
            if (h.ToMs is null) _holes[i] = h with { ToMs = Math.Min(cf, LiveFrom(h) ?? cf) };
            if (_holes[i].ToMs <= h.FromMs) _holes.RemoveAt(i);
        }

        // Added while we were not connected (or the set that announced it got no answer): the connect hole covers it only
        // from cf, so its older history needs a hole too.
        var fresh = firstRun ? loaded : loaded.Where(c => !_joined.Contains(c)).ToList();
        if (!firstRun && floor < cf)
            foreach (var part in fresh.Chunk(MaxConversations)) _holes.Add(new HoleState(NewId(), floor, cf, part));
        _joined.Clear(); // one no longer loaded joins again when it comes back
        _joined.UnionWith(loaded);
        MergeHoles();

        Stop();
        _connectHole = null;
        foreach (var part in loaded.Chunk(MaxConversations))
        {
            var id = NewId();
            _connectHole ??= id;
            _holes.Add(new HoleState(id, cf, null, part, nowMs));
        }

        return new ConnectResult(firstRun, epochChanged, clockBack, _connectHole,
            fresh.Count > 0 ? nowMs : null, fresh);
    }

    /// <summary>
    /// Where live packets took over from a hole with an open top: when it was opened plus the overlap (our estimate of the
    /// relay's clock may be a little off). Null when its top is fixed or the time unknown.
    /// </summary>
    private static long? LiveFrom(HoleState h) => h is { ToMs: null, OpenedMs: { } at } ? at + OverlapMs : null;

    /// <summary>
    /// Ends every open top where live packets took over, once <paramref name="nowMs"/> (relay time) is past it. A hole that
    /// waits (the page was hidden for hours) would otherwise end at "now" and stream again all that arrived live meanwhile.
    /// Call before <see cref="BuildStream"/>.
    /// </summary>
    public void CloseStaleTops(long nowMs)
    {
        for (var i = _holes.Count - 1; i >= 0; i--)
        {
            if (LiveFrom(_holes[i]) is not { } top || nowMs <= top) continue;
            if (top <= _holes[i].FromMs) _holes.RemoveAt(i);
            else _holes[i] = _holes[i] with { ToMs = top };
        }
    }

    /// <summary>
    /// Over <see cref="MaxHoles"/>: merges the two holes with the least between them, of those whose conversations fit in one.
    /// Call while every top is fixed.
    /// </summary>
    private void MergeHoles()
    {
        while (_holes.Count > MaxHoles)
        {
            _holes.Sort((a, b) => a.FromMs.CompareTo(b.FromMs));
            (int Low, int High, long Gap, string[] Conversations)? best = null;
            for (var i = 0; i < _holes.Count; i++)
                for (var j = i + 1; j < _holes.Count; j++)
                {
                    var gap = _holes[j].FromMs - _holes[i].ToMs!.Value;
                    if (best is { } b && gap >= b.Gap) continue;
                    var both = _holes[i].Conversations.Union(_holes[j].Conversations, StringComparer.Ordinal).ToArray();
                    if (both.Length <= MaxConversations) best = (i, j, gap, both);
                }
            if (best is not { } m) return;
            _holes[m.Low] = _holes[m.Low] with { ToMs = Math.Max(_holes[m.Low].ToMs!.Value, _holes[m.High].ToMs!.Value), Conversations = m.Conversations };
            _holes.RemoveAt(m.High);
        }
    }

    // ---- live ----

    /// <summary>A live packet's relay time was received. Never moves backwards (only <see cref="Connect"/>'s epoch reset does). Not for replayed packets.</summary>
    public bool Heard(long relayTimeMs)
    {
        if (LastHeardMs is { } lh && relayTimeMs <= lh) return false;
        LastHeardMs = relayTimeMs;
        return true;
    }

    // ---- joining and leaving ----

    /// <summary>
    /// A conversation enters the set: a hole for just it, from the beginning to <paramref name="nowMs"/>, which is also the time for its read
    /// marker. A first-run connect already joins every conversation, so do not also call this for those.
    /// </summary>
    public string Join(string conversation, long nowMs)
    {
        _joined.Add(conversation);
        var id = NewId();
        _holes.Add(new HoleState(id, EpochMs is { } e ? Floor(e) : 0, null, new[] { conversation }, nowMs));
        return id;
    }

    /// <summary>A conversation leaves (removed, key changed): out of every hole; holes left empty are dropped.</summary>
    public bool Leave(string conversation)
    {
        var changed = false;
        _joined.Remove(conversation);
        for (var i = _holes.Count - 1; i >= 0; i--)
        {
            var h = _holes[i];
            if (Array.IndexOf(h.Conversations, conversation) < 0) continue;
            changed = true;
            var rest = h.Conversations.Where(c => !string.Equals(c, conversation, StringComparison.Ordinal)).ToArray();
            if (rest.Length == 0) _holes.RemoveAt(i);
            else _holes[i] = h with { Conversations = rest };
        }
        return changed;
    }

    // ---- from when we are served a channel ----

    /// <summary>Our own stamp for this channel (its Direct side), as the server gave it last; null while it gave none.</summary>
    public HistoryStamp? StampOf(string channel) => _stamps.GetValueOrDefault(channel);

    /// <summary>
    /// The server gave us this stamp. True when it begins before the one we had: there is older history than what was read, so the channel's sides
    /// have to be joined anew. A channel that leaves keeps its stamp, for when it comes back.
    /// </summary>
    public bool SetStamp(string channel, HistoryStamp stamp)
    {
        var earlier = _stamps.TryGetValue(channel, out var had) && stamp.AfterMs < had.AfterMs;
        _stamps[channel] = stamp;
        return earlier;
    }

    // ---- streams ----

    /// <summary>
    /// A new stream (it makes every older one stale). Priority: the archive scroll first (when given),
    /// then every hole newest top first (open tops count as now; among those the most recently created first, so a fresh
    /// join leads).
    /// </summary>
    public StreamRequest BuildStream(ArchiveScroll? scroll = null)
    {
        Stop();
        var specs = new List<HoleSpec>();
        if (scroll is not null && scroll.BelowMs - 1 > 0)
            specs.Add(new HoleSpec($"a{_stream}", 0, scroll.BelowMs - 1, new[] { scroll.Conversation }));

        foreach (var (h, _) in _holes.Select((h, i) => (h, i))
                     .OrderByDescending(x => x.h.ToMs ?? long.MaxValue)
                     .ThenByDescending(x => x.i))
        {
            specs.Add(new HoleSpec(h.Id, h.FromMs, h.ToMs, h.Conversations));
            _streamHoles.Add(h.Id);
        }
        return new StreamRequest(_stream, specs.ToArray());
    }

    /// <summary>Ends the current stream (page hidden, a new connect): what it still reports is ignored.</summary>
    public void Stop()
    {
        _stream++;
        _streamHoles.Clear();
    }

    // The hole, when this stream is the current one and still has it; -1 otherwise.
    private int IndexOf(int stream, string hole)
        => stream == _stream && _streamHoles.Contains(hole) ? _holes.FindIndex(h => h.Id == hole) : -1;

    /// <summary>
    /// The first page of a hole: <paramref name="asOfMs"/> is History's clock, which fixes an open top (a hole that turns out
    /// empty is dropped).
    /// </summary>
    public void StartHole(int stream, string id, long asOfMs)
    {
        var i = IndexOf(stream, id);
        if (i < 0) return;
        var hole = _holes[i];

        // A quiet mesh sends no packets: the connect hole's start is the proof we are current, but only up to the hole's own
        // top. One that waited (the page was hidden) had its top fixed: above it only the live connection counts, and that
        // may have died without a word.
        var top = Math.Min(asOfMs, hole.ToMs ?? asOfMs);
        if (id == _connectHole && (LastHeardMs is not { } lh || top > lh)) LastHeardMs = top;

        if (hole.ToMs is not null) return;
        if (asOfMs <= hole.FromMs) _holes.RemoveAt(i);
        else _holes[i] = hole with { ToMs = asOfMs };
    }

    /// <summary>A hole was read to its end. False when this stream no longer has it.</summary>
    public bool CloseHole(int stream, string id)
    {
        var i = IndexOf(stream, id);
        if (i < 0) return false;
        _holes.RemoveAt(i);
        return true;
    }

    /// <summary>
    /// A history packet was handled by the router. Only a packet of a hole of the current stream moves that hole, and only
    /// downwards: the hole becomes <c>(From, relayTime - 1]</c>.
    /// </summary>
    public PacketOutcome OnPacketHandled(int stream, string id, long relayTimeMs)
    {
        var i = IndexOf(stream, id);
        if (i < 0) return PacketOutcome.Ignored;

        var hole = _holes[i];
        var top = relayTimeMs - 1;
        if (hole.ToMs is { } to && top >= to) return PacketOutcome.Ignored;
        if (top <= hole.FromMs)
        {
            _holes.RemoveAt(i);
            return PacketOutcome.HoleClosed;
        }
        _holes[i] = hole with { ToMs = top };
        return PacketOutcome.Moved;
    }

    // ---- persistence ----

    public HoleBookSnapshot Snapshot() => new(Relay, Node, EpochMs, LastHeardMs, _nextHole,
        _holes.Select(h => h with { Conversations = (string[])h.Conversations.Clone() }).ToArray(), _joined.ToArray(), SavedStamps());

    private Dictionary<string, string> SavedStamps() => _stamps.ToDictionary(s => s.Key, s => s.Value.Text, StringComparer.Ordinal);

    /// <summary>
    /// As <see cref="Snapshot"/>, but with everything up to <see cref="LastHeardMs"/> missing again: for when the saved
    /// messages were lost, so the next page load gets them from the relay. Read markers are not touched.
    /// </summary>
    public HoleBookSnapshot SnapshotWithAllMissing()
    {
        var floor = EpochMs is { } e ? Floor(e) : 0;
        var all = LastHeardMs is { } lh && lh > floor ? _joined.Chunk(MaxConversations).Select((part, i) => new HoleState("h" + (_nextHole + i), floor, lh, part)).ToArray() : [];
        return new(Relay, Node, EpochMs, LastHeardMs, _nextHole + all.Length, all, _joined.ToArray(), SavedStamps());
    }

    /// <summary>
    /// Rebuilds a book from a saved snapshot. Null, another relay or node, or damaged data gives a fresh book (a first run).
    /// </summary>
    public static HoleBook Restore(HoleBookSnapshot? snapshot, string relay, string node)
    {
        var book = new HoleBook(relay, node);
        if (snapshot is null || snapshot.Relay != relay || snapshot.Node != node || !Valid(snapshot)) return book;

        book.EpochMs = snapshot.EpochMs;
        book.LastHeardMs = snapshot.LastHeardMs;
        book._nextHole = Math.Max(1, snapshot.NextHoleId);
        book._joined.UnionWith(snapshot.Joined ?? []);
        foreach (var (channel, text) in snapshot.Stamps ?? [])
            if (HistoryStamp.TryParse(text, out var stamp)) book._stamps[channel] = stamp;
        foreach (var h in snapshot.Holes)
        {
            book._holes.Add(h with { Conversations = (string[])h.Conversations.Clone() });
            book._joined.UnionWith(h.Conversations);
            if (h.Id.Length > 1 && h.Id[0] == 'h' && long.TryParse(h.Id.AsSpan(1), out var n) && n >= book._nextHole)
                book._nextHole = n + 1;
        }
        return book;
    }

    /// <param name="allMissing">Save <see cref="SnapshotWithAllMissing"/> instead of the book as it is.</param>
    public string ToJson(bool allMissing = false) => JsonSerializer.Serialize(allMissing ? SnapshotWithAllMissing() : Snapshot(), HoleBookJson.Default.HoleBookSnapshot);

    /// <summary>As <see cref="Restore"/>, from the saved JSON (null or unreadable = fresh).</summary>
    public static HoleBook RestoreJson(string? json, string relay, string node)
    {
        HoleBookSnapshot? snapshot = null;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try { snapshot = JsonSerializer.Deserialize(json, HoleBookJson.Default.HoleBookSnapshot); }
            catch (JsonException) { }
        }
        return Restore(snapshot, relay, node);
    }

    private static bool Valid(HoleBookSnapshot s)
    {
        if (s.Holes is null || s.Joined?.Any(c => c is null) == true) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in s.Holes)
        {
            if (h is null || string.IsNullOrEmpty(h.Id) || !ids.Add(h.Id)) return false;
            if (h.Conversations is null || h.Conversations.Length == 0 || h.Conversations.Any(c => c is null)) return false;
            if (h.ToMs is { } to && to <= h.FromMs) return false;
        }
        return true;
    }

    private string NewId() => "h" + _nextHole++;

    private static long Floor(long epochMs) => Math.Max(0, epochMs - 1);
}

[JsonSerializable(typeof(HoleBookSnapshot))]
internal sealed partial class HoleBookJson : JsonSerializerContext;
