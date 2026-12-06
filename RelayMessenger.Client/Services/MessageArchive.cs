using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;

namespace RelayMessenger.Client.Services;

/// <summary>The (From, PacketId) of a message, as stored.</summary>
public sealed record MessageKey(uint From, uint Id);

/// <summary>
/// A chat message as saved on this device: what the thread needs to be rebuilt. <paramref name="Pending"/> is set on our
/// own message until it was handed to the relay (so one still waiting when the page closed comes back as "not sent").
/// </summary>
public sealed record StoredMessage(uint From, uint Id, uint To, string FromName, string Text, string? Channel, bool Direct, bool Out, long Ts, bool Pending)
{
    public MessageKey Key => new(From, Id);

    public static StoredMessage Of(ChatMessage m, bool pending) => new(m.From, m.PacketId, m.To, m.FromName, m.Text, m.Channel, m.IsDirect, m.IsOutgoing,
        new DateTimeOffset(DateTime.SpecifyKind(m.TimestampUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), pending);

    public ChatMessage ToChat() => new(Id, From, To, FromName, Text, Channel, Direct, Out, DateTimeOffset.FromUnixTimeMilliseconds(Ts).UtcDateTime);
}

/// <summary>The saved messages (IndexedDB). Calls are few and small; nothing here is called per packet.</summary>
public interface IMessageStore
{
    Task<IReadOnlyList<StoredMessage>> GetAllAsync();
    Task WriteAsync(IReadOnlyList<StoredMessage> put, IReadOnlyList<MessageKey> remove);
    Task ClearAsync();
    /// <summary>Calls <paramref name="flush"/> when the page is hidden or closing (a last chance to save).</summary>
    Task OnPageHiddenAsync(Func<Task> flush);
}

public sealed class MessageStoreInterop(IJSRuntime js) : IMessageStore
{
    private DotNetObjectReference<MessageStoreInterop>? _self;
    private Func<Task>? _flush;

    public async Task<IReadOnlyList<StoredMessage>> GetAllAsync()
        => await js.InvokeAsync<StoredMessage[]>("relayMessenger.messageStore.getAll") ?? [];

    public async Task WriteAsync(IReadOnlyList<StoredMessage> put, IReadOnlyList<MessageKey> remove)
        => await js.InvokeVoidAsync("relayMessenger.messageStore.write", put, remove);

    public async Task ClearAsync() => await js.InvokeVoidAsync("relayMessenger.messageStore.clear");

    public async Task OnPageHiddenAsync(Func<Task> flush)
    {
        _flush = flush;
        _self ??= DotNetObjectReference.Create(this);
        await js.InvokeVoidAsync("relayMessenger.messageStore.onHidden", _self);
    }

    [JSInvokable]
    public Task PageHidden() => _flush?.Invoke() ?? Task.CompletedTask;
}

/// <summary>What <see cref="MessageArchive.LoadAsync"/> found: messages to show (oldest first) and which of ours were never sent.</summary>
public sealed record ArchiveSnapshot(IReadOnlyList<ChatMessage> Messages, IReadOnlySet<MessageKey> Unsent)
{
    public static ArchiveSnapshot Empty { get; } = new([], new HashSet<MessageKey>());
}

/// <summary>
/// Keeps chat on this device: the messages (newest <see cref="MaxPerConversation"/> per conversation, in the
/// <see cref="IMessageStore"/>), the read markers and the deletion records (<see cref="MessageTombstones"/>, small, in
/// localStorage). Writes are batched: a change waits <see cref="WriteDelay"/> so a burst is one interop call, and nothing
/// here ever throws or blocks the inbound pump. Messages are plain text, with the same protection as the keys.
/// </summary>
public sealed class MessageArchive
{
    public const int MaxPerConversation = 500;
    private const string MetaKey = "mesh_messages_meta";

    private readonly IMessageStore _store;
    private readonly IStorageInterop _storage;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private readonly Dictionary<MessageKey, StoredMessage?> _pending = new(); // null = delete
    private readonly Dictionary<string, long> _read = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writing = new(1, 1);
    private bool _metaDirty, _timerArmed, _hookRegistered;
    private Task<ArchiveSnapshot>? _loadTask;

    public MessageArchive(IMessageStore store, IStorageInterop storage, ILogger<MessageArchive>? logger = null)
    {
        _store = store;
        _storage = storage;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        Tombstones = new MessageTombstones();
        Tombstones.Changed += () => { lock (_gate) { _metaDirty = true; } RequestFlush(immediate: true); };
    }

    public MessageTombstones Tombstones { get; }

    /// <summary>How long a change waits before it is written (a burst becomes one write). Tests shorten it.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.FromMilliseconds(400);

    public bool IsLoaded { get; private set; }

    /// <summary>Raised once the saved messages and read markers are loaded.</summary>
    public event Action? Loaded;

    /// <summary>The saved read markers (conversation id → time of the newest message read), once loaded.</summary>
    public IReadOnlyDictionary<string, long> ReadMarkers { get { lock (_gate) { return new Dictionary<string, long>(_read); } } }

    /// <summary>Loads once (later calls get the same result). Never throws: a failure is an empty archive.</summary>
    public Task<ArchiveSnapshot> LoadAsync() => _loadTask ??= LoadCoreAsync();

    private async Task<ArchiveSnapshot> LoadCoreAsync()
    {
        ArchiveSnapshot snapshot = ArchiveSnapshot.Empty;
        try
        {
            await LoadMetaAsync().ConfigureAwait(false);
            var stored = await _store.GetAllAsync().ConfigureAwait(false);
            snapshot = Build(stored);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Saved messages could not be loaded");
        }
        IsLoaded = true;
        Loaded?.Invoke();
        try
        {
            if (!_hookRegistered) { _hookRegistered = true; await _store.OnPageHiddenAsync(FlushAsync).ConfigureAwait(false); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "No page-hide hook for saved messages");
        }
        return snapshot;
    }

    private async Task LoadMetaAsync()
    {
        string? json = null;
        try { json = await _storage.GetItemAsync(MetaKey).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "No saved message state"); }
        if (string.IsNullOrEmpty(json)) return;
        try
        {
            var meta = JsonSerializer.Deserialize<Meta>(json);
            if (meta is null) return;
            Tombstones.Load(meta.Tombstones);
            lock (_gate) { foreach (var (id, ms) in meta.Read ?? new()) _read[id] = ms; }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Saved message state was unreadable");
        }
    }

    /// <summary>Applies the deletion records and the per-conversation cap; oldest first. Cut or deleted records are removed from the store.</summary>
    internal ArchiveSnapshot Build(IReadOnlyList<StoredMessage> stored)
    {
        var drop = new List<MessageKey>();
        var kept = new List<StoredMessage>();
        foreach (var s in stored)
        {
            // By key, not by a deletion's time: that is on the relay's clock and our stamps are not always. A delete the
            // store failed to apply cannot leave rows behind (FlushAsync then wipes the saved copy).
            if (Tombstones.IsHidden(s.ToChat(), replayed: false)) drop.Add(s.Key);
            else kept.Add(s);
        }
        var result = new List<StoredMessage>();
        foreach (var group in kept.GroupBy(s => MessageTombstones.ConversationId(s.ToChat())))
        {
            var ordered = group.OrderBy(s => s.Ts).ToList();
            var cut = Math.Max(0, ordered.Count - MaxPerConversation);
            drop.AddRange(ordered.Take(cut).Select(s => s.Key));
            result.AddRange(ordered.Skip(cut));
        }
        if (drop.Count > 0)
        {
            lock (_gate) { foreach (var k in drop) _pending[k] = null; }
            RequestFlush();
        }
        result.Sort((a, b) => a.Ts.CompareTo(b.Ts));
        var unsent = result.Where(s => s.Out && s.Pending).Select(s => s.Key).ToHashSet();
        return new ArchiveSnapshot(result.Select(s => s.ToChat()).ToList(), unsent);
    }

    /// <summary>Saves a message (new, or changed: a sent message is no longer pending).</summary>
    public void Save(ChatMessage m, bool pending)
    {
        lock (_gate) { _pending[new MessageKey(m.From, m.PacketId)] = StoredMessage.Of(m, pending); }
        RequestFlush();
    }

    public void Remove(IEnumerable<ChatMessage> messages)
    {
        lock (_gate) { foreach (var m in messages) _pending[new MessageKey(m.From, m.PacketId)] = null; }
        RequestFlush();
    }

    public void SaveReadMarkers(IReadOnlyDictionary<string, long> markers)
    {
        lock (_gate)
        {
            if (_read.Count == markers.Count && markers.All(p => _read.TryGetValue(p.Key, out var v) && v == p.Value)) return;
            _read.Clear();
            foreach (var (id, ms) in markers) _read[id] = ms;
            _metaDirty = true;
        }
        RequestFlush();
    }

    /// <summary>Deletes every saved message (read markers go too; the deletion records stay).</summary>
    public async Task ClearAsync()
    {
        lock (_gate) { _pending.Clear(); _read.Clear(); _metaDirty = true; }
        await _writing.WaitAsync().ConfigureAwait(false);
        try
        {
            await _store.ClearAsync().ConfigureAwait(false);
            await WriteMetaAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Saved messages could not be cleared");
        }
        finally { _writing.Release(); }
    }

    private void RequestFlush(bool immediate = false)
    {
        if (immediate) { _ = FlushAsync(); return; }
        lock (_gate)
        {
            if (_timerArmed) return;
            _timerArmed = true;
        }
        _ = FlushLaterAsync();
    }

    private async Task FlushLaterAsync()
    {
        await Task.Delay(WriteDelay).ConfigureAwait(false);
        lock (_gate) { _timerArmed = false; }
        await FlushAsync().ConfigureAwait(false);
    }

    /// <summary>Writes what is waiting now (one store call). Never throws.</summary>
    public async Task FlushAsync()
    {
        await _writing.WaitAsync().ConfigureAwait(false);
        try
        {
            List<StoredMessage> put;
            List<MessageKey> remove;
            lock (_gate)
            {
                put = _pending.Values.Where(v => v is not null).Select(v => v!).ToList();
                remove = _pending.Where(p => p.Value is null).Select(p => p.Key).ToList();
                _pending.Clear();
            }
            if (put.Count > 0 || remove.Count > 0)
            {
                try { await _store.WriteAsync(put, remove).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Messages could not be saved");
                    // Best effort, big hammer: what was deleted must not come back on the next load, so a failed delete
                    // wipes the saved copy (the mesh is lossy anyway; kept channels refill from the relay's history).
                    if (remove.Count > 0)
                    {
                        try { await _store.ClearAsync().ConfigureAwait(false); }
                        catch (Exception clearEx) when (clearEx is not OperationCanceledException) { _logger.LogWarning(clearEx, "Saved messages could not be wiped"); }
                    }
                }
            }
            await WriteMetaAsync().ConfigureAwait(false);
        }
        finally { _writing.Release(); }
    }

    private async Task WriteMetaAsync()
    {
        Meta meta;
        lock (_gate)
        {
            if (!_metaDirty) return;
            _metaDirty = false;
            meta = new Meta { Tombstones = Tombstones.ToDto(), Read = new Dictionary<string, long>(_read) };
        }
        try { await _storage.SetItemAsync(MetaKey, JsonSerializer.Serialize(meta)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Message state could not be saved"); }
    }

    private sealed class Meta
    {
        public MessageTombstones.Dto? Tombstones { get; set; }
        public Dictionary<string, long>? Read { get; set; }
    }
}
