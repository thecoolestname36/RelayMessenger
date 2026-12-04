using System.Text.Json.Serialization;

namespace RelayMessenger.Client.Services;

/// <summary>
/// What the user deleted on this device, so that relay history or a re-sent copy cannot bring it back: the (From,
/// PacketId) of every deleted message, and per conversation (and for "delete all") a relay time up to which stored
/// history is dropped. Bounded like the node database's removal times: the oldest records go first.
/// </summary>
public sealed class MessageTombstones
{
    /// <summary>The most single-message records kept.</summary>
    public const int MaxKeys = 2000;
    /// <summary>The most per-conversation "deleted up to" times kept.</summary>
    public const int MaxConversations = 500;

    private readonly object _gate = new();
    private readonly HashSet<(uint From, uint Id)> _keys = new();
    private readonly Queue<(uint From, uint Id)> _order = new();
    private readonly Dictionary<string, long> _upTo = new(StringComparer.Ordinal); // conversation id -> relay time (ms)
    private long _allUpTo;

    /// <summary>Raised when something was recorded (the archive saves it).</summary>
    public event Action? Changed;

    /// <summary>The stable text id of a conversation (also its read marker key): "c:name" or "d:node".</summary>
    public static string ConversationId(ConversationKey key) => key.DirectNode is { } n ? $"d:{n}" : $"c:{key.Channel}";

    public static string ConversationId(ChatMessage m) => m.IsDirect ? $"d:{(m.IsOutgoing ? m.To : m.From)}" : $"c:{m.Channel}";

    public static ConversationKey? KeyOf(string id)
    {
        if (id.StartsWith("c:", StringComparison.Ordinal)) return ConversationKey.ForChannel(id[2..]);
        if (id.StartsWith("d:", StringComparison.Ordinal) && uint.TryParse(id.AsSpan(2), out var n)) return ConversationKey.ForDirect(n);
        return null;
    }

    private static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    /// <summary>
    /// True when the message must not be shown: deleted itself, or (stored history only, not live traffic) not newer than
    /// the time its conversation, or everything, was deleted up to.
    /// </summary>
    public bool IsHidden(ChatMessage m, bool replayed)
    {
        lock (_gate)
        {
            if (_keys.Contains((m.From, m.PacketId))) return true;
            if (!replayed) return false;
            var ms = Ms(m.TimestampUtc);
            if (ms <= _allUpTo) return true;
            return _upTo.TryGetValue(ConversationId(m), out var t) && ms <= t;
        }
    }

    /// <summary>The relay time (Unix ms) up to which the conversation was deleted (its own record or "delete all"), or null when it never was.</summary>
    public long? DeletedUpTo(ConversationKey key)
    {
        lock (_gate)
        {
            var upTo = Math.Max(_allUpTo, _upTo.GetValueOrDefault(ConversationId(key)));
            return upTo > 0 ? upTo : null;
        }
    }

    /// <summary>
    /// True when a deleted conversation has nothing stored after its deletion, so a DM thread named by a relay summary
    /// stays away. <paramref name="newestStoredMs"/> is the summary's newest stored packet (relay time, Unix ms): a
    /// message written after the deletion while this device was away brings the thread back.
    /// </summary>
    public bool StaysDeleted(ConversationKey key, long? newestStoredMs)
        => DeletedUpTo(key) is { } upTo && (newestStoredMs is not { } newest || newest <= upTo);

    public void AddMessages(IEnumerable<(uint From, uint Id)> keys)
    {
        lock (_gate)
        {
            foreach (var k in keys)
            {
                if (!_keys.Add(k)) continue;
                _order.Enqueue(k);
            }
            while (_order.Count > MaxKeys) _keys.Remove(_order.Dequeue());
        }
        Changed?.Invoke();
    }

    public void DeleteConversation(ConversationKey key, DateTime upToUtc)
    {
        var id = ConversationId(key);
        lock (_gate)
        {
            var ms = Ms(upToUtc);
            _upTo[id] = _upTo.TryGetValue(id, out var old) ? Math.Max(old, ms) : ms;
            while (_upTo.Count > MaxConversations)
                _upTo.Remove(_upTo.OrderBy(p => p.Value).First().Key);
        }
        Changed?.Invoke();
    }

    /// <summary>Everything stored on the relay up to this time is dropped when fetched (conversations that had no record yet too).</summary>
    public void DeleteAll(DateTime upToUtc)
    {
        lock (_gate)
        {
            _allUpTo = Math.Max(_allUpTo, Ms(upToUtc));
            _upTo.Clear(); // the global time covers them
        }
        Changed?.Invoke();
    }

    // ---- Persistence (a small JSON document, kept with the read markers) ----

    public sealed class Dto
    {
        [JsonPropertyName("keys")] public List<long[]> Keys { get; set; } = new();
        [JsonPropertyName("upTo")] public Dictionary<string, long> UpTo { get; set; } = new();
        [JsonPropertyName("all")] public long All { get; set; }
    }

    public Dto ToDto()
    {
        lock (_gate)
        {
            return new Dto
            {
                Keys = _order.Select(k => new[] { (long)k.From, (long)k.Id }).ToList(),
                UpTo = new Dictionary<string, long>(_upTo),
                All = _allUpTo,
            };
        }
    }

    public void Load(Dto? dto)
    {
        if (dto is null) return;
        lock (_gate)
        {
            foreach (var k in dto.Keys ?? [])
            {
                if (k is not { Length: 2 } || k[0] < 0 || k[0] > uint.MaxValue || k[1] < 0 || k[1] > uint.MaxValue) continue;
                var key = ((uint)k[0], (uint)k[1]);
                if (_keys.Add(key)) _order.Enqueue(key);
            }
            while (_order.Count > MaxKeys) _keys.Remove(_order.Dequeue());
            foreach (var (id, ms) in dto.UpTo ?? new()) _upTo[id] = Math.Max(_upTo.GetValueOrDefault(id), ms);
            _allUpTo = Math.Max(_allUpTo, dto.All);
        }
    }
}
