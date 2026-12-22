using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Whether this device loads a conversation's stored history, and from when (docs/history-switch-plan.md). A per-device
/// choice that never reaches the relay or the mesh: on unless turned off, and a starting point (relay time) set each time it
/// is turned back on, so history from before that moment is never loaded.
/// <para>
/// A channel's choice lives in its <see cref="ChannelConfig"/> (so removing and re-adding it clears the choice). A DM has no
/// saved record, so its choice is a small localStorage entry by the other node's number; only non-default entries are saved.
/// A change of our own key (our node number changes with it) makes every DM a new conversation on the relay, so their
/// starting points are cleared and the switches keep their position.
/// </para>
/// </summary>
public sealed class HistoryChoiceService
{
    /// <summary>localStorage key of the DM choices (JSON object: the peer's node number to its choice).</summary>
    public const string StorageKey = "history_dm_choice";

    /// <summary>One DM's saved choice. <paramref name="Load"/> false = turned off; <paramref name="FromMs"/> = the relay time loading was last turned on.</summary>
    internal sealed record DirectChoice(bool Load = true, long? FromMs = null)
    {
        /// <summary>The default choice is never saved.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsDefault => Load && FromMs is null;
    }

    private readonly ChannelService _channels;
    private readonly IStorageInterop _storage;
    private readonly IMqttService _mqtt;
    private readonly MeshIdentityService _identity;
    private readonly ILogger _logger;
    private Dictionary<uint, DirectChoice> _direct = new();
    private Task? _loadTask;
    private uint? _node; // our node number as last seen: a different one after an identity change means a new key

    public HistoryChoiceService(ChannelService channels, IStorageInterop storage, IMqttService mqtt, MeshIdentityService identity,
        ILogger<HistoryChoiceService>? logger = null)
    {
        _channels = channels ?? throw new ArgumentNullException(nameof(channels));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _mqtt = mqtt ?? throw new ArgumentNullException(nameof(mqtt));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _node = identity.Current?.NodeNum;
        _identity.OnIdentityChanged += OnIdentityChanged;
    }

    /// <summary>Raised when a choice changed (views re-render).</summary>
    public event Action? OnChanged;

    /// <summary>Does this device load the conversation's stored history? Yes unless turned off (also before the choices are loaded).</summary>
    public bool Loads(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.DirectNode is { } peer) return !_direct.TryGetValue(peer, out var d) || d.Load;
        return _channels.Find(key.Channel)?.LoadHistory ?? true;
    }

    /// <summary>The relay time nothing older than which is loaded (the last off-to-on), or null for no starting point.</summary>
    public long? FromMs(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.DirectNode is { } peer) return _direct.TryGetValue(peer, out var d) ? d.FromMs : null;
        return _channels.Find(key.Channel)?.HistoryFromMs;
    }

    /// <summary>
    /// Turns loading on or off at once. Off to on sets the starting point to now on the relay's clock (never the device's
    /// alone); on to off keeps it; no change does nothing. An unknown channel does nothing.
    /// </summary>
    public async Task SetLoadAsync(ConversationKey key, bool load)
    {
        ArgumentNullException.ThrowIfNull(key);
        await EnsureLoadedAsync().ConfigureAwait(false);
        if (Loads(key) == load) return;
        var from = load ? DateTimeOffset.UtcNow.Add(_mqtt.RelayClockOffset).ToUnixTimeMilliseconds() : FromMs(key);
        if (key.DirectNode is { } peer)
        {
            var choice = new DirectChoice(load, from);
            if (choice.IsDefault) _direct.Remove(peer); else _direct[peer] = choice;
            await SaveDirectAsync().ConfigureAwait(false);
        }
        else if (key.Channel is { } name && _channels.Find(name) is not null)
        {
            await _channels.SetHistoryChoiceAsync(name, load, from).ConfigureAwait(false);
        }
        else return;
        OnChanged?.Invoke();
    }

    /// <summary>Loads the saved DM choices once (and our node number); later calls wait for the same load. Never throws.</summary>
    public Task EnsureLoadedAsync() => _loadTask ??= LoadAsync();

    private async Task LoadAsync()
    {
        try { _node ??= (await _identity.GetAsync().ConfigureAwait(false)).NodeNum; }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Own node number unknown"); }
        try
        {
            var json = await _storage.GetItemAsync(StorageKey).ConfigureAwait(false);
            if (string.IsNullOrEmpty(json)) return;
            var stored = JsonSerializer.Deserialize<Dictionary<string, DirectChoice?>>(json);
            if (stored is null) return;
            var loaded = new Dictionary<uint, DirectChoice>();
            foreach (var (text, choice) in stored)
            {
                // Anything unusable is the default: a peer that is not a node number, no entry, a default entry or a bad time.
                if (!uint.TryParse(text, out var peer) || choice is null || choice.IsDefault || choice.FromMs is <= 0) continue;
                loaded[peer] = choice;
            }
            // Anything loaded while the read was pending (a switch flipped at once) wins over the saved copy.
            foreach (var (peer, choice) in _direct) loaded[peer] = choice;
            _direct = loaded;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Saved history choices were unreadable; using the defaults");
        }
        catch (Exception ex) when (ex is JSException)
        {
            _logger.LogWarning(ex, "Saved history choices could not be read; using the defaults");
        }
    }

    private async Task SaveDirectAsync()
    {
        try
        {
            await _storage.SetItemAsync(StorageKey, JsonSerializer.Serialize(_direct.ToDictionary(p => p.Key.ToString(), p => p.Value))).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JSException)
        {
            // A local choice: when storage is full or blocked it still applies, for this visit.
            _logger.LogWarning(ex, "Could not save the history choices; they are kept for this visit only.");
        }
    }

    /// <summary>
    /// Our key changed (the node number with it): every DM is a new conversation on the relay, so no starting point carries
    /// over. A rename or other change to the identity (same node number) leaves them alone.
    /// </summary>
    private void OnIdentityChanged()
    {
        var node = _identity.Current?.NodeNum;
        var changed = _node is { } before && node is { } now && before != now;
        _node = node ?? _node;
        if (!changed) return;
        _ = ClearDirectStartingPointsAsync();
    }

    private async Task ClearDirectStartingPointsAsync()
    {
        try
        {
            await EnsureLoadedAsync().ConfigureAwait(false);
            if (!_direct.Values.Any(d => d.FromMs is not null)) return;
            _direct = _direct
                .Select(p => (p.Key, Choice: p.Value with { FromMs = null }))
                .Where(p => !p.Choice.IsDefault)
                .ToDictionary(p => p.Key, p => p.Choice);
            await SaveDirectAsync().ConfigureAwait(false);
            OnChanged?.Invoke();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not clear the DM history starting points");
        }
    }
}
