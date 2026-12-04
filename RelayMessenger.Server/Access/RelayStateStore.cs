using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Access;

/// <summary>A channel an admin keeps: who kept it (node id such as <c>!0a0b0c0d</c>) and when.</summary>
public sealed record KeptChannel(ConversationId Conversation, string By, DateTime AtUtc);

/// <summary>An identity the admin approved: its public key (base64), the name it gave, who approved it and when. Its node is the key's.</summary>
public sealed record ApprovedIdentity(string Key, string Label, string By, DateTime AtUtc)
{
    /// <summary>The key's node (<c>!xxxxxxxx</c>), derived, never stored.</summary>
    public string Node => KeyText.Node(KeyText.NodeOf(Key));
}

/// <summary>An approved user's "keep history" on one conversation, owned by a key (<see cref="OwnerKey"/>, base64).</summary>
public sealed record Lease(ConversationId Conversation, string OwnerKey, DateTime AtUtc)
{
    /// <summary>The owner's node (<c>!xxxxxxxx</c>), derived from the key, for display.</summary>
    public string Owner => KeyText.Node(KeyText.NodeOf(OwnerKey));
}

/// <summary>
/// The relay's state file (<c>leases.json</c>): kept channels, approved identities and leases. It holds no secrets (public
/// keys, node numbers, channel names, labels, times). It is rewritten atomically on every change so a crash never leaves
/// half a file, and loaded once at start-up. Thread-safe (one lock); it never calls out while holding it.
/// </summary>
public sealed class RelayStateStore
{
    /// <summary>Safeguard: the most leases one identity may hold (only there to catch client bugs).</summary>
    public const int MaxLeasesPerIdentity = 500;

    private readonly string _path;
    private readonly ILogger<RelayStateStore> _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly List<KeptChannel> _kept = new();
    private readonly List<ApprovedIdentity> _approved = new();
    private readonly List<Lease> _leases = new();
    private readonly Dictionary<ConversationId, int> _leaseCount = new(); // the hot path (every publish) asks IsStored

    public RelayStateStore(string filePath, ILogger<RelayStateStore> logger, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        _path = filePath;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        Load();
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // ---- Kept channels ----

    /// <summary>A snapshot of the kept channels, oldest first.</summary>
    public IReadOnlyList<KeptChannel> Kept { get { lock (_gate) return _kept.ToArray(); } }

    public bool IsKept(ConversationId id)
    {
        lock (_gate) return _kept.Exists(k => k.Conversation == id);
    }

    /// <summary>Keeps a channel. False when it is already kept or is not a channel (direct messages are never kept).</summary>
    public bool AddKept(ConversationId channel, string byNode)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (channel.IsDirect) return false;
        lock (_gate)
        {
            if (_kept.Exists(k => k.Conversation == channel)) return false;
            _kept.Add(new KeptChannel(channel, byNode ?? "", Now));
            Save();
            return true;
        }
    }

    public bool RemoveKept(ConversationId channel)
    {
        lock (_gate)
        {
            if (_kept.RemoveAll(k => k.Conversation == channel) == 0) return false;
            Save();
            return true;
        }
    }

    // ---- Approved identities ----

    public IReadOnlyList<ApprovedIdentity> Approved { get { lock (_gate) return _approved.ToArray(); } }

    /// <summary>Whether this key (canonical base64, see <see cref="KeyText"/>) is approved.</summary>
    public bool IsApproved(string key)
    {
        lock (_gate) return _approved.Exists(a => a.Key == key);
    }

    /// <summary>Approves a key. False when it already is.</summary>
    public bool AddApproved(string key, string label, string byNode)
    {
        lock (_gate)
        {
            if (_approved.Exists(a => a.Key == key)) return false;
            _approved.Add(new ApprovedIdentity(key, label, byNode ?? "", Now));
            Save();
            return true;
        }
    }

    /// <summary>Removes the approval only; the caller removes the leases (see <see cref="RemoveLeasesOf"/>).</summary>
    public bool RemoveApproved(string key)
    {
        lock (_gate)
        {
            if (_approved.RemoveAll(a => a.Key == key) == 0) return false;
            Save();
            return true;
        }
    }

    // ---- Leases ----

    public IReadOnlyList<Lease> Leases { get { lock (_gate) return _leases.ToArray(); } }

    /// <summary>Kept, or at least one lease: the relay stores this conversation's packets.</summary>
    public bool IsStored(ConversationId id)
    {
        lock (_gate) return _leaseCount.ContainsKey(id) || _kept.Exists(k => k.Conversation == id);
    }

    public bool HasLease(ConversationId id, string ownerKey)
    {
        lock (_gate) return _leases.Exists(l => l.Conversation == id && l.OwnerKey == ownerKey);
    }

    public int LeaseCount(string ownerKey)
    {
        lock (_gate) return _leases.Count(l => l.OwnerKey == ownerKey);
    }

    /// <summary>The conversations this owner leases.</summary>
    public IReadOnlyList<ConversationId> LeasesOf(string ownerKey)
    {
        lock (_gate) return _leases.Where(l => l.OwnerKey == ownerKey).Select(l => l.Conversation).ToArray();
    }

    /// <summary>The leases on one conversation.</summary>
    public IReadOnlyList<Lease> LeasesOn(ConversationId id)
    {
        lock (_gate) return _leases.Where(l => l.Conversation == id).ToArray();
    }

    /// <summary>Every leased direct-message conversation that includes <paramref name="node"/> (distinct).</summary>
    public IReadOnlyList<ConversationId> LeasedDirects(uint node)
    {
        lock (_gate) return _leases.Where(l => l.Conversation.Includes(node)).Select(l => l.Conversation).Distinct().ToArray();
    }

    /// <summary>Adds a lease. False when this owner already holds it.</summary>
    public bool AddLease(ConversationId id, string ownerKey)
    {
        lock (_gate)
        {
            if (_leases.Exists(l => l.Conversation == id && l.OwnerKey == ownerKey)) return false;
            _leases.Add(new Lease(id, ownerKey, Now));
            _leaseCount[id] = _leaseCount.GetValueOrDefault(id) + 1;
            Save();
            return true;
        }
    }

    /// <summary>Removes the leases matching the conversation (or every conversation when null) and owner (or every owner when null); returns them.</summary>
    public IReadOnlyList<Lease> RemoveLeases(ConversationId? id, string? ownerKey)
    {
        lock (_gate)
        {
            var gone = _leases.Where(l => (id is null || l.Conversation == id) && (ownerKey is null || l.OwnerKey == ownerKey)).ToArray();
            if (gone.Length == 0) return gone;
            _leases.RemoveAll(l => (id is null || l.Conversation == id) && (ownerKey is null || l.OwnerKey == ownerKey));
            foreach (var l in gone)
            {
                if (_leaseCount.GetValueOrDefault(l.Conversation) <= 1) _leaseCount.Remove(l.Conversation);
                else _leaseCount[l.Conversation]--;
            }
            Save();
            return gone;
        }
    }

    /// <summary>Removes every lease of one owner; returns them.</summary>
    public IReadOnlyList<Lease> RemoveLeasesOf(string ownerKey) => RemoveLeases(null, ownerKey);

    // ---- File ----

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject
                ?? throw new JsonException("The state file is not a JSON object.");
            foreach (var entry in root["kept"] as JsonArray ?? [])
            {
                if (TryReadKept(entry, out var k) && !_kept.Exists(x => x.Conversation == k.Conversation)) _kept.Add(k);
                else _logger.LogWarning("Skipping an invalid entry in the kept list of {File}.", _path);
            }
            foreach (var entry in root["approved"] as JsonArray ?? [])
            {
                if (TryReadApproved(entry, out var a) && !_approved.Exists(x => x.Key == a.Key)) _approved.Add(a);
                else _logger.LogWarning("Skipping an invalid entry in the approved list of {File}.", _path);
            }
            foreach (var entry in root["leases"] as JsonArray ?? [])
            {
                if (TryReadLease(entry, out var l) && !_leases.Exists(x => x.Conversation == l.Conversation && x.OwnerKey == l.OwnerKey))
                {
                    _leases.Add(l);
                    _leaseCount[l.Conversation] = _leaseCount.GetValueOrDefault(l.Conversation) + 1;
                }
                else _logger.LogWarning("Skipping an invalid entry in the leases list of {File}.", _path);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidCastException)
        {
            _kept.Clear();
            _approved.Clear();
            _leases.Clear();
            _leaseCount.Clear();
            var bad = _path + ".bad";
            _logger.LogWarning(ex, "State file {File} is corrupt; moving it to {Bad} and starting empty.", _path, bad);
            try { File.Move(_path, bad, overwrite: true); }
            catch (IOException moveError) { _logger.LogWarning(moveError, "Could not move the corrupt state file."); }
        }
    }

    private static bool TryReadTime(string? text, out DateTime when)
        => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out when);

    private static string TimeText(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static bool TryReadKept(JsonNode? node, out KeptChannel kept)
    {
        kept = null!;
        try
        {
            if (node is not JsonObject o) return false;
            var name = o["channel"]?.GetValue<string>();
            var hash = o["hash"]?.GetValue<int>();
            var by = o["by"]?.GetValue<string>() ?? "";
            if (hash is null or < 0 or > 255 || !ConversationId.IsValidChannelName(name)) return false;
            if (!TryReadTime(o["at"]?.GetValue<string>(), out var when)) return false;
            kept = new KeptChannel(ConversationId.Channel(name!, (byte)hash.Value), by, when);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return false; }
    }

    private static bool TryReadApproved(JsonNode? node, out ApprovedIdentity approved)
    {
        approved = null!;
        try
        {
            if (node is not JsonObject o) return false;
            var key = KeyText.Normalize(o["key"]?.GetValue<string>());
            if (key is null) return false;
            if (!TryReadTime(o["at"]?.GetValue<string>(), out var when)) return false;
            approved = new ApprovedIdentity(key, o["label"]?.GetValue<string>() ?? "", o["by"]?.GetValue<string>() ?? "", when);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return false; }
    }

    private static bool TryReadLease(JsonNode? node, out Lease lease)
    {
        lease = null!;
        try
        {
            if (node is not JsonObject o) return false;
            var ownerKey = KeyText.Normalize(o["ownerKey"]?.GetValue<string>());
            if (ownerKey is null || !TryReadTime(o["at"]?.GetValue<string>(), out var when)) return false;

            ConversationId id;
            if (o["dm"] is JsonArray { Count: 2 } dm)
            {
                if (!KeyText.TryParseNode(dm[0]?.GetValue<string>(), out var a) || !KeyText.TryParseNode(dm[1]?.GetValue<string>(), out var b)) return false;
                if (a == b || a == 0 || b == 0 || a == uint.MaxValue || b == uint.MaxValue) return false;
                id = ConversationId.Direct(a, b);
            }
            else
            {
                var name = o["channel"]?.GetValue<string>();
                var hash = o["hash"]?.GetValue<int>();
                if (hash is null or < 0 or > 255 || !ConversationId.IsValidChannelName(name)) return false;
                id = ConversationId.Channel(name!, (byte)hash.Value);
            }
            lease = new Lease(id, ownerKey, when);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException) { return false; }
    }

    /// <summary>Writes <c>file.tmp</c> then moves it over the real file, so readers see the old or the new file, never half. Caller holds the lock.</summary>
    private void Save()
    {
        var kept = new JsonArray();
        foreach (var k in _kept)
        {
            kept.Add(new JsonObject
            {
                ["channel"] = k.Conversation.ChannelName,
                ["hash"] = (int)k.Conversation.ChannelHash,
                ["by"] = k.By,
                ["at"] = TimeText(k.AtUtc),
            });
        }
        var approved = new JsonArray();
        foreach (var a in _approved)
            approved.Add(new JsonObject { ["key"] = a.Key, ["label"] = a.Label, ["by"] = a.By, ["at"] = TimeText(a.AtUtc) });
        var leases = new JsonArray();
        foreach (var l in _leases)
        {
            var o = new JsonObject();
            if (l.Conversation.IsDirect) o["dm"] = new JsonArray(KeyText.Node(l.Conversation.NodeA), KeyText.Node(l.Conversation.NodeB));
            else { o["channel"] = l.Conversation.ChannelName; o["hash"] = (int)l.Conversation.ChannelHash; }
            o["ownerKey"] = l.OwnerKey;
            o["at"] = TimeText(l.AtUtc);
            leases.Add(o);
        }
        var root = new JsonObject { ["kept"] = kept, ["approved"] = approved, ["leases"] = leases };
        var dir = Path.GetDirectoryName(Path.GetFullPath(_path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _path, overwrite: true);
    }
}
