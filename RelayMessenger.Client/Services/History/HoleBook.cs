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
/// older history was asked for already (it arrived, or a hole covers it).
/// </summary>
public sealed record HoleBookSnapshot(string Relay, string Node, long? EpochMs, long? LastHeardMs, long NextHoleId, HoleState[] Holes, string[]? Joined = null);

/// <summary>
/// What <see cref="HoleBook.Connect"/> did. <see cref="ConnectHoleId"/> is null when nothing is loaded.
/// <see cref="Joined"/> are the conversations that joined now: every loaded one on a first run, afterwards those added (or
/// switched on) while we were not connected. The caller sets each one's read marker to <see cref="ReadMarkerMs"/> (its older
/// history then arrives already read); null when none joined.
/// </summary>
public sealed record ConnectResult(bool FirstRun, bool EpochChanged, bool ClockWentBack, string? ConnectHoleId, long? ReadMarkerMs, IReadOnlyList<string> Joined);

/// <summary>
/// <see cref="HoleId"/> is null when the join needs no hole (loading from now on). <see cref="ReadMarkerMs"/> is the join
/// time the caller sets as the conversation's read marker.
/// </summary>
public sealed record JoinResult(string? HoleId, long ReadMarkerMs);

/// <summary>Scrolling past the saved archive: stream <see cref="Conversation"/> below relay time <see cref="BelowMs"/> (exclusive), first.</summary>
public sealed record ArchiveScroll(string Conversation, long BelowMs);

/// <summary>What to read: a new stream id and the holes in priority order (none = stop).</summary>
public sealed record StreamRequest(string StreamId, HoleSpec[] Holes);

public enum MarkerOutcome
{
    /// <summary>Another stream, an unknown hole, or nothing to book.</summary>
    Ignored,
    /// <summary>A hole's top was fixed (or it turned out empty and was dropped).</summary>
    HoleStarted,
    /// <summary>A hole is finished and closed.</summary>
    HoleClosed,
}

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
/// A hole's top moves down as its own tagged packets are handled: a handled packet at relay time t leaves
/// <c>(From, t - 1]</c>, because relay times are unique integers and the stream is strictly newest first.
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
    private readonly string _streamPrefix;
    private long _nextHole = 1;
    private long _streamCounter;
    private string? _currentStream;
    private readonly HashSet<string> _streamHoles = new(StringComparer.Ordinal);
    private string? _connectHole;
    private readonly HashSet<string> _joined = new(StringComparer.Ordinal);

    /// <param name="streamPrefix">Prefix of stream ids (no colon); random per instance when null, so ids differ across page loads.</param>
    public HoleBook(string relay, string node, string? streamPrefix = null)
    {
        Relay = relay;
        Node = node;
        _streamPrefix = streamPrefix ?? Guid.NewGuid().ToString("N")[..6] + "-";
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
    public bool StreamFinished => _currentStream is not null && !_holes.Any(h => _streamHoles.Contains(h.Id));

    // ---- connect ----

    /// <summary>
    /// Every connect (first load, reload, reconnect, wake), after the SUBACK and <c>POST /history/sync</c>. Clips the saved holes
    /// to the relay's epoch, drops conversations that are no longer loaded, opens the connect hole and removes what it
    /// already covers from older holes. A conversation that was not here at the last connect joins: one more hole asks for
    /// what it had before the connect hole. The previous stream is forgotten: call <see cref="BuildStream"/> next.
    /// <paramref name="nowMs"/> (relay time estimate) is the read marker of those that join, and when the connect hole opened.
    /// <paramref name="fromMs"/>: where a conversation's loading starts (null = the beginning); the relay applies it exactly.
    /// </summary>
    public ConnectResult Connect(long relayEpochMs, IEnumerable<string> loadedConversations, long nowMs, Func<string, long?>? fromMs = null)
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
        // a hole whose top was never fixed (its start marker never came) ends at cf, or where live packets took over if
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
        if (!firstRun)
        {
            var older = fresh.Where(c => (fromMs?.Invoke(c) ?? 0) < cf).ToArray();
            var start = older.Length == 0 ? cf : Math.Max(floor, older.Min(c => fromMs?.Invoke(c) ?? 0));
            if (start < cf) foreach (var part in older.Chunk(MaxConversations)) _holes.Add(new HoleState(NewId(), start, cf, part));
        }
        _joined.Clear(); // one no longer loaded joins again when it comes back
        _joined.UnionWith(loaded);
        MergeHoles();

        _currentStream = null;
        _streamHoles.Clear();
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
    /// A conversation enters the set with load on: a hole for just it, from <paramref name="fromMs"/> (null = the
    /// beginning) to now. No hole when <paramref name="fromMs"/> is not before <paramref name="nowMs"/> (loading turned on
    /// just now: live covers everything from here). The result carries the read-marker time to set: the join time.
    /// A first-run connect already joins every loaded conversation, so do not also call this for those.
    /// </summary>
    public JoinResult Join(string conversation, long? fromMs, long nowMs)
    {
        string? id = null;
        _joined.Add(conversation);
        if (fromMs is not { } f || f < nowMs)
        {
            var floor = EpochMs is { } e ? Floor(e) : 0;
            id = NewId();
            _holes.Add(new HoleState(id, Math.Max(fromMs ?? 0, floor), null, new[] { conversation }, nowMs));
        }
        return new JoinResult(id, nowMs);
    }

    /// <summary>A conversation leaves (load off, removed, key changed): out of every hole; holes left empty are dropped.</summary>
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

    // ---- streams ----

    /// <summary>
    /// A new stream (new id each time, which makes every older one stale). Priority: the archive scroll first (when given),
    /// then every hole newest top first (open tops count as now; among those the most recently created first, so a fresh
    /// join leads).
    /// </summary>
    public StreamRequest BuildStream(ArchiveScroll? scroll = null)
    {
        var id = NextStreamId();
        var specs = new List<HoleSpec>();
        if (scroll is not null && scroll.BelowMs - 1 > 0)
            specs.Add(new HoleSpec($"a{_streamCounter}", 0, scroll.BelowMs - 1, new[] { scroll.Conversation }));

        foreach (var (h, _) in _holes.Select((h, i) => (h, i))
                     .OrderByDescending(x => x.h.ToMs ?? long.MaxValue)
                     .ThenByDescending(x => x.i))
        {
            specs.Add(new HoleSpec(h.Id, h.FromMs, h.ToMs, h.Conversations));
            _streamHoles.Add(h.Id);
        }
        return new StreamRequest(id, specs.ToArray());
    }

    /// <summary>A stream with no holes (page hidden): everything of the old stream becomes stale.</summary>
    public StreamRequest Stop() => new(NextStreamId(), Array.Empty<HoleSpec>());

    private string NextStreamId()
    {
        _streamCounter++;
        _currentStream = _streamPrefix + _streamCounter;
        _streamHoles.Clear();
        return _currentStream;
    }

    /// <summary>Progress of the stream. Markers of any other stream are ignored.</summary>
    public MarkerOutcome OnMarker(StreamMarker m)
    {
        if (_currentStream is null || !string.Equals(m.Stream, _currentStream, StringComparison.Ordinal)) return MarkerOutcome.Ignored;
        if (m.Hole is null || !_streamHoles.Contains(m.Hole)) return MarkerOutcome.Ignored;
        var i = _holes.FindIndex(h => h.Id == m.Hole);
        if (i < 0) return MarkerOutcome.Ignored;

        if (m.Done)
        {
            _holes.RemoveAt(i);
            return MarkerOutcome.HoleClosed;
        }
        if (m.AsOfMs is not { } asOf) return MarkerOutcome.Ignored;

        // A quiet mesh sends no packets: the connect hole's start is the proof we are current up to asOf.
        if (m.Hole == _connectHole && (LastHeardMs is not { } lh || asOf > lh)) LastHeardMs = asOf;

        var hole = _holes[i];
        if (hole.ToMs is null)
        {
            if (asOf <= hole.FromMs) _holes.RemoveAt(i);
            else _holes[i] = hole with { ToMs = asOf };
        }
        return MarkerOutcome.HoleStarted;
    }

    /// <summary>
    /// A history packet was handled by the router . <paramref name="holeTag"/> names its
    /// stream and hole (<see cref="HoleTag"/>), <paramref name="relayTimeMs"/> its relay time. Only a packet of a hole of the current stream
    /// moves that hole, and only downwards: the hole becomes <c>(From, relayTime - 1]</c>.
    /// </summary>
    public PacketOutcome OnPacketHandled(string? holeTag, long? relayTimeMs)
    {
        if (relayTimeMs is not { } t || _currentStream is null) return PacketOutcome.Ignored;
        if (!HoleTag.TryParse(holeTag, out var stream, out var holeId)) return PacketOutcome.Ignored;
        if (!string.Equals(stream, _currentStream, StringComparison.Ordinal) || !_streamHoles.Contains(holeId)) return PacketOutcome.Ignored;
        var i = _holes.FindIndex(h => h.Id == holeId);
        if (i < 0) return PacketOutcome.Ignored;

        var hole = _holes[i];
        var top = t - 1;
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
        _holes.Select(h => h with { Conversations = (string[])h.Conversations.Clone() }).ToArray(), _joined.ToArray());

    /// <summary>
    /// As <see cref="Snapshot"/>, but with everything up to <see cref="LastHeardMs"/> missing again: for when the saved
    /// messages were lost, so the next page load gets them from the relay. Read markers are not touched.
    /// </summary>
    public HoleBookSnapshot SnapshotWithAllMissing()
    {
        var floor = EpochMs is { } e ? Floor(e) : 0;
        var all = LastHeardMs is { } lh && lh > floor ? _joined.Chunk(MaxConversations).Select((part, i) => new HoleState("h" + (_nextHole + i), floor, lh, part)).ToArray() : [];
        return new(Relay, Node, EpochMs, LastHeardMs, _nextHole + all.Length, all, _joined.ToArray());
    }

    /// <summary>
    /// Rebuilds a book from a saved snapshot. Null, another relay or node, or damaged data gives a fresh book (a first run).
    /// </summary>
    public static HoleBook Restore(HoleBookSnapshot? snapshot, string relay, string node, string? streamPrefix = null)
    {
        var book = new HoleBook(relay, node, streamPrefix);
        if (snapshot is null || snapshot.Relay != relay || snapshot.Node != node || !Valid(snapshot)) return book;

        book.EpochMs = snapshot.EpochMs;
        book.LastHeardMs = snapshot.LastHeardMs;
        book._nextHole = Math.Max(1, snapshot.NextHoleId);
        book._joined.UnionWith(snapshot.Joined ?? []);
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
    public static HoleBook RestoreJson(string? json, string relay, string node, string? streamPrefix = null)
    {
        HoleBookSnapshot? snapshot = null;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try { snapshot = JsonSerializer.Deserialize(json, HoleBookJson.Default.HoleBookSnapshot); }
            catch (JsonException) { }
        }
        return Restore(snapshot, relay, node, streamPrefix);
    }

    private static bool Valid(HoleBookSnapshot s)
    {
        if (s.Holes is null || s.Joined?.Any(c => c is null) == true) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in s.Holes)
        {
            if (h is null || string.IsNullOrEmpty(h.Id) || h.Id.Contains(':') || !ids.Add(h.Id)) return false;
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
