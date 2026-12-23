namespace RelayMessenger.Client.Services;

/// <summary>
/// The messages this page holds, one list per conversation (<see cref="MessageTombstones.ConversationId(ChatMessage)"/>), each
/// sorted by time, relay time and arrival, so an insert is a binary search, a trim cuts the front, and history that streams in
/// (newest first, beside live traffic) stays cheap. A message is known by its sender and packet id and is held once.
/// Not thread safe: the router calls it under its lock.
/// </summary>
internal sealed class MessageThreads
{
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

    private readonly Dictionary<string, List<Entry>> _threads = new(StringComparer.Ordinal);
    private readonly HashSet<(uint From, uint Id)> _known = new();
    private readonly Dictionary<string, ChatMessage[]> _snapshots = new(StringComparer.Ordinal); // per conversation, until it changes
    private ChatMessage[]? _all; // the same for every message
    private long _seq;

    public bool Contains(uint from, uint id) => _known.Contains((from, id));

    /// <summary>Adds the message in its place; false when it is held already.</summary>
    public bool Add(ChatMessage message)
    {
        if (!_known.Add((message.From, message.PacketId))) return false;
        var conversation = MessageTombstones.ConversationId(message);
        if (!_threads.TryGetValue(conversation, out var list)) _threads[conversation] = list = new List<Entry>();
        var entry = new Entry(message, _seq++);
        int lo = 0, hi = list.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (list[mid].CompareTo(entry) < 0) lo = mid + 1; else hi = mid;
        }
        list.Insert(lo, entry);
        Stale(conversation);
        return true;
    }

    /// <summary>Every message, oldest first: a merge of the sorted lists.</summary>
    public IReadOnlyList<ChatMessage> All()
    {
        if (_all is not null) return _all;
        var lists = _threads.Values.ToArray();
        var all = new ChatMessage[lists.Sum(l => l.Count)];
        var next = new int[lists.Length];
        var heap = new PriorityQueue<int, Entry>(lists.Length);
        for (var k = 0; k < lists.Length; k++) heap.Enqueue(k, lists[k][0]); // a list is never empty
        for (var n = 0; heap.TryDequeue(out var k, out _); n++)
        {
            all[n] = lists[k][next[k]].Message;
            if (++next[k] < lists[k].Count) heap.Enqueue(k, lists[k][next[k]]);
        }
        return _all = all;
    }

    /// <summary>One conversation's messages, oldest first. Costs nothing while it has not changed.</summary>
    public IReadOnlyList<ChatMessage> In(string conversation)
    {
        if (_snapshots.TryGetValue(conversation, out var cached)) return cached;
        if (!_threads.TryGetValue(conversation, out var list)) return [];
        return _snapshots[conversation] = list.ConvertAll(e => e.Message).ToArray();
    }

    public ChatMessage? Find(string conversation, uint from, uint id)
        => _known.Contains((from, id)) && _threads.TryGetValue(conversation, out var list) && IndexOf(list, from, id) is >= 0 and var i ? list[i].Message : null;

    /// <summary>Puts <paramref name="now"/> where <paramref name="held"/> is (the same place in the thread, perhaps with a new id). False when it is not held any more.</summary>
    public bool Replace(ChatMessage held, ChatMessage now)
    {
        var conversation = MessageTombstones.ConversationId(held);
        if (!_threads.TryGetValue(conversation, out var list)) return false;
        var i = IndexOf(list, held.From, held.PacketId);
        if (i < 0) return false;
        _known.Remove((held.From, held.PacketId));
        _known.Add((now.From, now.PacketId));
        list[i] = list[i] with { Message = now };
        Stale(conversation);
        return true;
    }

    /// <summary>Drops the conversation's oldest messages beyond <paramref name="cap"/>, and returns them.</summary>
    public List<ChatMessage> Trim(string conversation, int cap)
    {
        if (!_threads.TryGetValue(conversation, out var list) || list.Count <= cap) return [];
        var removed = list.GetRange(0, list.Count - cap).ConvertAll(e => e.Message);
        list.RemoveRange(0, removed.Count);
        foreach (var m in removed) _known.Remove((m.From, m.PacketId));
        Stale(conversation);
        return removed;
    }

    /// <summary>Removes the messages <paramref name="match"/> picks, and returns them newest first.</summary>
    public List<ChatMessage> Remove(Func<ChatMessage, bool> match)
    {
        var gone = new List<Entry>();
        foreach (var (conversation, list) in _threads.ToArray())
        {
            var picked = list.FindAll(e => match(e.Message));
            if (picked.Count == 0) continue;
            gone.AddRange(picked);
            foreach (var e in picked) _known.Remove((e.Message.From, e.Message.PacketId));
            list.RemoveAll(e => !_known.Contains((e.Message.From, e.Message.PacketId)));
            if (list.Count == 0) _threads.Remove(conversation);
            Stale(conversation);
        }
        gone.Sort((a, b) => b.CompareTo(a));
        return gone.ConvertAll(e => e.Message);
    }

    /// <summary>Whether a conversation has more than reactions: a reaction never starts one.</summary>
    public bool HasShown(string conversation) => _threads.TryGetValue(conversation, out var list) && list.Exists(e => !e.Message.IsReaction);

    /// <summary>The nodes there are direct messages with.</summary>
    public List<uint> DirectPeers()
        => _threads.Where(t => t.Value[0].Message.IsMessage && HasShown(t.Key))
            .Select(t => t.Value[0].Message is var m && m.IsOutgoing ? m.To : m.From).ToList();

    // From the end: what is looked up is nearly always recent.
    private static int IndexOf(List<Entry> list, uint from, uint id) => list.FindLastIndex(e => e.Message.From == from && e.Message.PacketId == id);

    private void Stale(string conversation)
    {
        _all = null;
        _snapshots.Remove(conversation);
    }
}
