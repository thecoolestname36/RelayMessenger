using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>
/// <see cref="IKeepStore"/> in <c>history.json</c>: <c>{ "kept": [{channel, hash, keyId, by, at}], "leases": [{channel, hash,
/// keyId | dm: [a, b], ownerKey, at}] }</c> (times are Unix ms). Loaded on first use (a disabled module reads the file
/// only when a user is revoked), rewritten atomically on every change (temp file, then move), a corrupt file is moved to <c>.bad</c> and the store
/// starts empty. With no path it is memory only. Thread-safe (one lock, never held while calling out).
/// </summary>
public sealed class JsonKeepStore(string? filePath, ILogger<JsonKeepStore> logger) : IKeepStore
{
    private readonly object _gate = new();
    private readonly List<KeptChannel> _kept = [];
    private readonly List<Lease> _leases = [];
    private KeepSnapshot _snapshot = KeepSnapshot.Empty;
    private bool _loaded;

    public Task<KeepSnapshot> GetAsync(CancellationToken ct = default)
    {
        lock (_gate) { EnsureLoaded(); return Task.FromResult(_snapshot); }
    }

    public Task<bool> AddKeptAsync(KeyedConversationId channel, string byNode, long atMs, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (channel.IsDirect) return Task.FromResult(false);
        lock (_gate)
        {
            EnsureLoaded();
            if (_kept.Exists(k => k.Conversation == channel)) return Task.FromResult(false);
            _kept.Add(new KeptChannel(channel, byNode ?? "", atMs));
            Commit();
            return Task.FromResult(true);
        }
    }

    public Task<bool> RemoveKeptAsync(KeyedConversationId channel, CancellationToken ct = default)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_kept.RemoveAll(k => k.Conversation == channel) == 0) return Task.FromResult(false);
            Commit();
            return Task.FromResult(true);
        }
    }

    public Task<bool> AddLeaseAsync(KeyedConversationId conversation, string ownerKey, long atMs, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        lock (_gate)
        {
            EnsureLoaded();
            if (_leases.Exists(l => l.Conversation == conversation && l.OwnerKey == ownerKey)) return Task.FromResult(false);
            _leases.Add(new Lease(conversation, ownerKey, atMs));
            Commit();
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<Lease>> RemoveLeasesAsync(KeyedConversationId? conversation, string? ownerKey, CancellationToken ct = default)
    {
        lock (_gate)
        {
            EnsureLoaded();
            bool Match(Lease l) => (conversation is null || l.Conversation == conversation) && (ownerKey is null || l.OwnerKey == ownerKey);
            var gone = _leases.Where(Match).ToArray();
            if (gone.Length > 0)
            {
                _leases.RemoveAll(Match);
                Commit();
            }
            return Task.FromResult<IReadOnlyList<Lease>>(gone);
        }
    }

    // ---- File ----

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        if (filePath is not null && File.Exists(filePath)) Load();
        _snapshot = new KeepSnapshot(_kept.ToArray(), _leases.ToArray());
    }

    private void Commit()
    {
        try { Save(); }
        catch
        {
            // Not saved = not changed: the lists go back to what readers see, so the change can be tried again.
            _kept.Clear(); _kept.AddRange(_snapshot.Kept);
            _leases.Clear(); _leases.AddRange(_snapshot.Leases);
            throw;
        }
        _snapshot = new KeepSnapshot(_kept.ToArray(), _leases.ToArray());
    }

    private void Load()
    {
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(filePath!)) as JsonObject
                ?? throw new JsonException("The state file is not a JSON object.");
            foreach (var entry in root["kept"] as JsonArray ?? [])
            {
                if (TryReadKept(entry, out var k) && !_kept.Exists(x => x.Conversation == k.Conversation)) _kept.Add(k);
                else logger.LogWarning("Skipping an invalid entry in the kept list of {File}.", filePath);
            }
            foreach (var entry in root["leases"] as JsonArray ?? [])
            {
                if (TryReadLease(entry, out var l) && !_leases.Exists(x => x.Conversation == l.Conversation && x.OwnerKey == l.OwnerKey)) _leases.Add(l);
                else logger.LogWarning("Skipping an invalid entry in the leases list of {File}.", filePath);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidCastException)
        {
            _kept.Clear();
            _leases.Clear();
            var bad = filePath + ".bad";
            logger.LogWarning(ex, "State file {File} is corrupt; moving it to {Bad} and starting empty.", filePath, bad);
            try { File.Move(filePath!, bad, overwrite: true); }
            catch (IOException moveError) { logger.LogWarning(moveError, "Could not move the corrupt state file."); }
        }
    }

    private static bool TryReadChannel(JsonObject o, out KeyedConversationId id)
    {
        id = null!;
        var name = o["channel"]?.GetValue<string>();
        var hash = o["hash"]?.GetValue<int>();
        var keyId = o["keyId"]?.GetValue<string>();
        if (hash is null or < 0 or > 255 || !ConversationId.IsValidChannelName(name) || !ChannelKeyId.IsValid(keyId)) return false;
        id = KeyedConversationId.Channel(name!, (byte)hash.Value, keyId!);
        return true;
    }

    private static bool TryReadKept(JsonNode? node, out KeptChannel kept)
    {
        kept = null!;
        try
        {
            if (node is not JsonObject o || !TryReadChannel(o, out var id)) return false;
            kept = new KeptChannel(id, o["by"]?.GetValue<string>() ?? "", o["at"]?.GetValue<long>() ?? 0);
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
            var ownerKey = HistoryKeys.Normalize(o["ownerKey"]?.GetValue<string>());
            if (ownerKey is null) return false;
            KeyedConversationId id;
            if (o["dm"] is JsonArray { Count: 2 } dm)
            {
                if (!HistoryKeys.TryParseNode(dm[0]?.GetValue<string>(), out var a) || !HistoryKeys.TryParseNode(dm[1]?.GetValue<string>(), out var b)) return false;
                if (a == b || a == 0 || b == 0 || a == uint.MaxValue || b == uint.MaxValue) return false;
                id = KeyedConversationId.Direct(a, b);
            }
            else if (!TryReadChannel(o, out id)) return false;
            lease = new Lease(id, ownerKey, o["at"]?.GetValue<long>() ?? 0);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException) { return false; }
    }

    /// <summary>Writes <c>file.tmp</c> then moves it over the real file, so readers see the old or the new file, never half. Caller holds the lock.</summary>
    private void Save()
    {
        if (filePath is null) return;
        var kept = new JsonArray();
        foreach (var k in _kept)
            kept.Add(new JsonObject
            {
                ["channel"] = k.Conversation.ChannelName,
                ["hash"] = (int)k.Conversation.ChannelHash,
                ["keyId"] = k.Conversation.KeyId,
                ["by"] = k.By,
                ["at"] = k.AtMs,
            });
        var leases = new JsonArray();
        foreach (var l in _leases)
        {
            var o = new JsonObject();
            if (l.Conversation.IsDirect) o["dm"] = new JsonArray(HistoryKeys.Node(l.Conversation.NodeA), HistoryKeys.Node(l.Conversation.NodeB));
            else { o["channel"] = l.Conversation.ChannelName; o["hash"] = (int)l.Conversation.ChannelHash; o["keyId"] = l.Conversation.KeyId; }
            o["ownerKey"] = l.OwnerKey;
            o["at"] = l.AtMs;
            leases.Add(o);
        }
        var root = new JsonObject { ["kept"] = kept, ["leases"] = leases };
        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = filePath + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, filePath, overwrite: true);
    }
}
