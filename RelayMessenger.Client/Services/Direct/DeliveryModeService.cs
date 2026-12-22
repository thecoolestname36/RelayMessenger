using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;

namespace RelayMessenger.Client.Services.Direct;

/// <summary>
/// The per-device, per-DM state of Direct delivery (docs/direct-delivery-plan.md, Client, State): whether the user turned it
/// off and since when it was last turned on, whether the DM is a request that waits (with the sender's key and when it began),
/// and a contact link opened for that person with its token. One localStorage key, kept per own node (a new key of ours
/// is a new node, so it starts with nothing) and per peer; only non-default entries are saved. Whether the other person
/// was seen on the web app is the node's (<see cref="NodeService.GetWebSinceMs"/>). Unreadable data means no entries; nothing
/// here throws.
/// </summary>
public sealed class DeliveryModeService
{
    public const string StorageKey = "delivery_mode";

    private sealed record Entry
    {
        public bool Off { get; init; }
        public long? OnSinceMs { get; init; }
        public bool Waiting { get; init; }
        public string? WaitingKey { get; init; }
        public long? WaitingSinceMs { get; init; }
        public bool LinkOpened { get; init; }
        public string? Invite { get; init; }

        [JsonIgnore]
        public bool IsDefault => this == new Entry();
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    private readonly NodeService _nodes;
    private readonly IStorageInterop _storage;
    private readonly MeshIdentityService _identity;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Dictionary<uint, Dictionary<uint, Entry>> _entries = new(); // own node -> peer -> entry
    private Task? _loadTask;
    private uint? _node;

    public DeliveryModeService(NodeService nodes, IStorageInterop storage, MeshIdentityService identity, ILogger<DeliveryModeService>? logger = null)
    {
        _nodes = nodes ?? throw new ArgumentNullException(nameof(nodes));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _node = identity.Current?.NodeNum;
        _identity.OnIdentityChanged += OnIdentityChanged;
    }

    /// <summary>Raised when something changed (views re-render).</summary>
    public event Action? OnChanged;

    // ---- Reading ----

    private Entry EntryOf(uint peer)
    {
        lock (_gate) return _node is { } own && _entries.TryGetValue(own, out var m) && m.TryGetValue(peer, out var e) ? e : new Entry();
    }

    /// <summary>Direct when the person was seen on the web app and the user has not turned it off; else Broadcast.</summary>
    public DeliveryMode ModeOf(uint peer) => !IsLocked(peer) && !IsOff(peer) ? DeliveryMode.Direct : DeliveryMode.Broadcast;

    /// <summary>The user turned Direct off for this DM (also while it is locked, or before any message).</summary>
    public bool IsOff(uint peer) => EntryOf(peer).Off;

    /// <summary>The person was never seen on the web app: nothing to choose, it is Broadcast.</summary>
    public bool IsLocked(uint peer) => _nodes.GetWebSinceMs(peer) is null;

    /// <summary>From when the DM is Direct: the later of <see cref="NodeService.GetWebSinceMs"/> and when the user last turned it on. Null when never seen.</summary>
    public long? SinceMs(uint peer)
    {
        if (_nodes.GetWebSinceMs(peer) is not { } seen) return null;
        return EntryOf(peer).OnSinceMs is { } on ? Math.Max(seen, on) : seen;
    }

    /// <summary>The DM's state as <see cref="DeliveryRules"/> reads it. <paramref name="hasConversation"/>: an approved DM with them exists.</summary>
    public DmState StateOf(uint peer, bool hasConversation)
    {
        var standing = IsWaiting(peer) ? Standing.Waiting : hasConversation ? Standing.Approved : Standing.Unknown;
        return new DmState(!IsLocked(peer), IsOff(peer), SinceMs(peer), standing);
    }

    // ---- The switch ----

    /// <summary>
    /// Turns Direct on at <paramref name="relayNowMs"/> (the relay's current time). Refused (false) while locked; also false
    /// when it was not off (nothing changes, so the starting point never moves). True when it went from off to on: the
    /// caller then sends one empty <c>mode</c>.
    /// </summary>
    public async Task<bool> TurnOnAsync(uint peer, long relayNowMs)
    {
        if (IsLocked(peer)) return false;
        return await ChangeAsync(peer, e => e.Off ? e with { Off = false, OnSinceMs = relayNowMs } : e).ConfigureAwait(false);
    }

    /// <summary>Turns Direct off, any time (also when locked or before a message); it holds until the user turns it on. True when it changed.</summary>
    public Task<bool> TurnOffAsync(uint peer) => ChangeAsync(peer, e => e.Off ? e : e with { Off = true });

    // ---- A request that waits ----

    public bool IsWaiting(uint peer) => EntryOf(peer).Waiting;

    /// <summary>The peers whose request waits, with when each began (relay time), for <see cref="MessageRequests.RequestsToDrop"/>.</summary>
    public IReadOnlyList<WaitingRequest> Requests
    {
        get
        {
            lock (_gate)
                return _node is { } own && _entries.TryGetValue(own, out var m)
                    ? m.Where(p => p.Value.Waiting).Select(p => new WaitingRequest(p.Key, p.Value.WaitingSinceMs ?? 0)).ToList()
                    : [];
        }
    }

    public IReadOnlyList<uint> WaitingPeers => Requests.Select(r => r.Peer).ToList();

    /// <summary>The sender's public key a Direct text of the request brought, or null (a request made by a Broadcast text has none). Survives a reload.</summary>
    public byte[]? WaitingKey(uint peer) => FromBase64(EntryOf(peer).WaitingKey, 32);

    /// <summary>When the request began to wait (relay time), or null when none waits.</summary>
    public long? WaitingSinceMs(uint peer) => EntryOf(peer) is { Waiting: true } e ? e.WaitingSinceMs : null;

    /// <summary>
    /// Marks the DM as a request that waits since <paramref name="sinceMs"/> (relay time), with the sender's
    /// <paramref name="key"/> when a Direct text brought one. Already waiting: the earlier start stays and a key is filled in only
    /// where there is none. Returns false when <paramref name="key"/> differs from the one held (see <see cref="NoteWaitingKeyAsync"/>).
    /// </summary>
    public async Task<bool> SetWaitingAsync(uint peer, long sinceMs, byte[]? key = null)
    {
        var fits = true;
        await ChangeAsync(peer, e =>
        {
            var held = FromBase64(e.WaitingKey, 32);
            fits = key is null || held is null || held.AsSpan().SequenceEqual(key);
            return e with
            {
                Waiting = true,
                WaitingSinceMs = e.Waiting && e.WaitingSinceMs is { } at ? Math.Min(at, sinceMs) : sinceMs,
                WaitingKey = held is null && key is { Length: 32 } ? Convert.ToBase64String(key) : e.WaitingKey,
            };
        }).ConfigureAwait(false);
        return fits;
    }

    /// <summary>
    /// A later Direct text for a waiting request: its key fills in where there is none and never replaces a different one.
    /// True when it fits (filled, or the same); false when it differs (the caller drops that text as a key mismatch) or no request waits.
    /// </summary>
    public async Task<bool> NoteWaitingKeyAsync(uint peer, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32 || !IsWaiting(peer)) return false;
        var fits = true;
        await ChangeAsync(peer, e =>
        {
            if (!e.Waiting) { fits = false; return e; }
            var held = FromBase64(e.WaitingKey, 32);
            fits = held is null || held.AsSpan().SequenceEqual(key);
            return held is null ? e with { WaitingKey = Convert.ToBase64String(key) } : e;
        }).ConfigureAwait(false);
        return fits;
    }

    /// <summary>Ends the waiting (Approve, or the user wrote); the key and start go with it.</summary>
    public Task ClearWaitingAsync(uint peer) => ChangeAsync(peer, e => e with { Waiting = false, WaitingKey = null, WaitingSinceMs = null });

    // ---- An opened contact link ----

    /// <summary>A link was opened for this person: no request is needed from them.</summary>
    public bool LinkOpened(uint peer) => EntryOf(peer).LinkOpened;

    /// <summary>The token of the link opened for that person, put in our texts to them until the first text comes back; null when none.</summary>
    public byte[]? InviteFor(uint peer) => FromBase64(EntryOf(peer).Invite, ContactLink.TokenLength);

    /// <summary>Notes that the person's link was opened. A <paramref name="token"/> replaces the one held; null keeps it.</summary>
    public Task MarkLinkOpenedAsync(uint peer, byte[]? token)
        => ChangeAsync(peer, e => e with { LinkOpened = true, Invite = token is { Length: ContactLink.TokenLength } ? Convert.ToBase64String(token) : e.Invite });

    /// <summary>The first text came back: the token is no longer put in our texts. The link stays opened.</summary>
    public Task ClearInviteAsync(uint peer) => ChangeAsync(peer, e => e with { Invite = null });

    // ---- Forgetting ----

    /// <summary>The conversation was deleted (or a request denied): its entry goes.</summary>
    public async Task ForgetAsync(uint peer)
    {
        await EnsureLoadedAsync().ConfigureAwait(false);
        bool removed;
        lock (_gate) {
            removed = _node is { } own && _entries.TryGetValue(own, out var m) && m.Remove(peer);
            if (removed) Prune(_node!.Value);
        }
        await SaveAndNotifyAsync(removed).ConfigureAwait(false);
    }

    /// <summary>Every conversation was deleted: all entries of this node go.</summary>
    public async Task ForgetAllAsync()
    {
        await EnsureLoadedAsync().ConfigureAwait(false);
        bool removed;
        lock (_gate) removed = _node is { } own && _entries.Remove(own);
        await SaveAndNotifyAsync(removed).ConfigureAwait(false);
    }

    // ---- Storage ----

    /// <summary>Loads the saved entries once (and our node number); later calls wait for the same load. Never throws.</summary>
    public Task EnsureLoadedAsync() => _loadTask ??= LoadAsync();

    private async Task LoadAsync()
    {
        try { _node ??= (await _identity.GetAsync().ConfigureAwait(false)).NodeNum; }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Own node number unknown"); }
        try
        {
            var json = await _storage.GetItemAsync(StorageKey).ConfigureAwait(false);
            if (string.IsNullOrEmpty(json)) return;
            var stored = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Entry?>?>>(json, Json);
            if (stored is null) return;
            var loaded = new Dictionary<uint, Dictionary<uint, Entry>>();
            foreach (var (ownText, peers) in stored)
            {
                if (!uint.TryParse(ownText, out var own) || peers is null) continue;
                foreach (var (peerText, entry) in peers)
                {
                    // Anything unusable is no entry: a peer that is not a node number, nothing in it, or a bad time.
                    if (!uint.TryParse(peerText, out var peer) || entry is null || entry.IsDefault) continue;
                    if (entry.OnSinceMs is <= 0 || entry.WaitingSinceMs is <= 0) continue;
                    if (!loaded.TryGetValue(own, out var m)) loaded[own] = m = new();
                    m[peer] = entry;
                }
            }
            lock (_gate)
            {
                // What changed while the read was pending wins over the saved copy.
                foreach (var (own, peers) in _entries)
                {
                    if (!loaded.TryGetValue(own, out var m)) loaded[own] = m = new();
                    foreach (var (peer, entry) in peers) m[peer] = entry;
                }
                _entries = loaded;
            }
            OnChanged?.Invoke();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or JSException)
        {
            _logger.LogWarning(ex, "Saved delivery modes were unreadable; using none");
        }
    }

    private async Task<bool> ChangeAsync(uint peer, Func<Entry, Entry> change)
    {
        await EnsureLoadedAsync().ConfigureAwait(false);
        bool changed;
        lock (_gate)
        {
            if (_node is not { } own) return false;
            if (!_entries.TryGetValue(own, out var m)) _entries[own] = m = new();
            var before = m.GetValueOrDefault(peer) ?? new Entry();
            var after = change(before);
            changed = after != before;
            if (changed) { if (after.IsDefault) m.Remove(peer); else m[peer] = after; }
            Prune(own);
        }
        await SaveAndNotifyAsync(changed).ConfigureAwait(false);
        return changed;
    }

    private void Prune(uint own)
    {
        if (_entries.TryGetValue(own, out var m) && m.Count == 0) _entries.Remove(own);
    }

    private async Task SaveAndNotifyAsync(bool changed)
    {
        if (!changed) return;
        string json;
        lock (_gate)
            json = JsonSerializer.Serialize(_entries.ToDictionary(o => o.Key.ToString(), o => o.Value.ToDictionary(p => p.Key.ToString(), p => p.Value)), Json);
        try { await _storage.SetItemAsync(StorageKey, json).ConfigureAwait(false); }
        catch (Exception ex) when (ex is JSException)
        {
            // A local choice: when storage is full or blocked it still applies, for this visit.
            _logger.LogWarning(ex, "Could not save the delivery modes; they are kept for this visit only.");
        }
        OnChanged?.Invoke();
    }

    private void OnIdentityChanged()
    {
        _node = _identity.Current?.NodeNum ?? _node;
        OnChanged?.Invoke();
    }

    private static byte[]? FromBase64(string? text, int length)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try { return Convert.FromBase64String(text) is { } b && b.Length == length ? b : null; }
        catch (FormatException) { return null; }
    }
}
