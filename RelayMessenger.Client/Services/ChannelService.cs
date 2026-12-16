using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>How an offered channel (an invite link) compares with the saved ones.</summary>
public enum ChannelMatch
{
    /// <summary>No saved channel has this name.</summary>
    New,
    /// <summary>The same name and key is already saved.</summary>
    Joined,
    /// <summary>A saved channel has this name with another key (threads are kept per name).</summary>
    KeyDiffers,
    /// <summary>The same name and key, but the link's position sharing (requests on/off, precision) differs from the saved one.</summary>
    PositionDiffers,
}

/// <summary>
/// A user-configured channel. <paramref name="Psk"/> is base64 ("AQ==" = default key, "" = no encryption).
/// <paramref name="PositionPrecision"/> is the channel's precision (bits 10..19, or 32 = precise; see
/// <see cref="Services.PositionPrecision"/>), remembered even while both position switches are off, and used by both.
/// <paramref name="BroadcastPosition"/> marks the one channel (at most one) our position is broadcast on;
/// <paramref name="PositionRequests"/> lets this channel answer position requests (any number of channels). A broadcasting
/// channel always answers requests too (<see cref="ChannelService"/> keeps that true when it saves).
/// <paramref name="ShowOnMap"/> shows this channel's nodes and waypoints on the map (default on; a channel saved before the field
/// existed loads as shown). A local choice: invite links never carry it.
/// <paramref name="LoadHistory"/> is whether this device loads the channel's stored history (default on) and
/// <paramref name="HistoryFromMs"/> the relay time it was last turned back on (null = no starting point: nothing older is
/// loaded once set). Both are local choices too: invite links never carry them, and a rename or key change (a new conversation
/// on the relay) clears the starting point and keeps the switch.
/// <paramref name="Notify"/> is this device's notifications switch (default off) and <paramref name="PushKey"/> the channel's
/// notifications key from an invite (docs/push-notifications-poc-plan.md). Neither is part of <see cref="ChannelMatch"/> or of
/// the relay conversation id.
/// </summary>
public sealed record ChannelConfig(string Name, string Psk, int PositionPrecision = Services.PositionPrecision.DefaultBits,
    bool BroadcastPosition = false, bool PositionRequests = false, bool ShowOnMap = true, bool LoadHistory = true, long? HistoryFromMs = null, bool Notify = false, string? PushKey = null)
{
    /// <summary>Either switch is on: this channel may carry our position (broadcast, request replies, our requests).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SharesPosition => BroadcastPosition || PositionRequests;
}

/// <summary>Stores and exposes the channels (name + PSK) this client listens and sends on.</summary>
public sealed class ChannelService
{
    private const string StorageKey = "mesh_channels";
    private readonly IStorageInterop _storage;
    private readonly ILogger<ChannelService> _logger;
    private readonly DefaultChannelOptions _options;
    private IReadOnlyList<ChannelConfig> _configs;
    private IReadOnlyList<MeshChannel> _channels;

    public ChannelService(IStorageInterop storage, ILogger<ChannelService> logger, IOptions<DefaultChannelOptions>? options = null)
    {
        _storage = storage;
        _logger = logger;
        _options = options?.Value ?? new DefaultChannelOptions();
        _configs = DefaultConfigs();
        _channels = Expand(_configs);
    }

    public IReadOnlyList<ChannelConfig> Configs => _configs;
    public IReadOnlyList<MeshChannel> Channels => _channels;
    public MeshChannel? Primary => _channels.Count > 0 ? _channels[0] : null;

    public event Action? OnChannelsChanged;

    /// <summary>
    /// A channel was renamed (old name, new name), raised after the save and before <see cref="OnChannelsChanged"/>. Services
    /// keyed by channel name (node records) carry their entries over.
    /// </summary>
    public event Action<string, string>? OnChannelRenamed;

    /// <summary>The Meshtastic default key (index 1), as used by LongFast.</summary>
    public const string DefaultPsk = "AQ==";

    private static List<ChannelConfig> BuiltInConfigs() => [new ChannelConfig("Default", DefaultPsk, Services.PositionPrecision.DefaultBits)];

    /// <summary>
    /// The channel a browser starts with: the operator's <c>DefaultChannel</c> (a name longer than <see cref="MaxNameLength"/> is
    /// cut to fit; any other invalid entry is logged and ignored), or
    /// a channel named "Default" on the default key when none is set or it is not usable. Position sharing is off either way unless the operator sets it.
    /// </summary>
    private List<ChannelConfig> DefaultConfigs()
    {
        if (string.IsNullOrWhiteSpace(_options.Name)) return BuiltInConfigs();
        var c = new ChannelConfig(FitName(_options.Name.Trim()), _options.Psk?.Trim() ?? "", _options.PositionPrecision ?? Services.PositionPrecision.DefaultBits,
            _options.BroadcastPosition, _options.PositionRequests);
        if (!TryValidate(c, out var error))
        {
            _logger.LogWarning("DefaultChannel '{Name}' ignored: {Error}", c.Name, error);
            return BuiltInConfigs();
        }
        return Normalize([c]);
    }

    /// <summary>Meshtastic's channel name limit (<c>ChannelSettings.name max_size:12</c>, one byte of which ends the string).</summary>
    public const int MaxNameLength = 11;

    /// <summary>
    /// An operator's starting channel name cut to <see cref="MaxNameLength"/>: every later save checks all channels, so a longer
    /// one would make adding, joining or reordering channels fail. Never splits a surrogate pair.
    /// </summary>
    private string FitName(string name)
    {
        if (name.Length <= MaxNameLength) return name;
        var cut = name[..(char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength)].TrimEnd();
        _logger.LogWarning("DefaultChannel name '{Name}' is longer than {Max} characters; using '{Cut}'", name, MaxNameLength, cut);
        return cut;
    }

    /// <summary>Index of the channel our position is broadcast on, or null when none broadcasts it.</summary>
    public int? BroadcastIndex
    {
        get
        {
            for (var i = 0; i < _configs.Count; i++) if (_configs[i].BroadcastPosition) return i;
            return null;
        }
    }

    /// <summary>The channel our position is broadcast on, or null.</summary>
    public ChannelConfig? BroadcastChannel => BroadcastIndex is { } i ? _configs[i] : null;

    /// <summary>True when any channel has either position switch on (broadcast or requests).</summary>
    public bool AnySharesPosition => _configs.Any(c => c.SharesPosition);

    /// <summary>The saved channel named <paramref name="name"/> (exact), or null.</summary>
    public ChannelConfig? Find(string? name) => name is null ? null : _configs.FirstOrDefault(c => c.Name == name);

    /// <summary>
    /// The list with channel <paramref name="index"/> broadcasting our position (and so no other one), or none when
    /// <paramref name="index"/> is null. The new broadcast channel answers requests too; every other channel keeps its
    /// request setting and its precision.
    /// </summary>
    public static List<ChannelConfig> WithBroadcast(IReadOnlyList<ChannelConfig> list, int? index)
        => list.Select((c, i) => i == index
            ? c with { BroadcastPosition = true, PositionRequests = true }
            : c.BroadcastPosition ? c with { BroadcastPosition = false } : c).ToList();

    /// <summary>Makes <paramref name="index"/> the broadcast channel (turning broadcasting off elsewhere); null: none. Precision is never changed.</summary>
    public Task SetBroadcastAsync(int? index, CancellationToken ct = default)
    {
        if (index is { } i && (i < 0 || i >= _configs.Count)) throw new ArgumentOutOfRangeException(nameof(index));
        return SaveAsync(WithBroadcast(_configs, index), ct);
    }

    /// <summary>
    /// Moves a channel to another place in the list (as the Meshtastic app's long-press reorder): the first one is the
    /// primary. Every channel keeps its key and its position and precision choices. Out-of-range or same places do nothing.
    /// </summary>
    public Task MoveAsync(int from, int to, CancellationToken ct = default)
    {
        if (from < 0 || from >= _configs.Count || to < 0 || to >= _configs.Count || from == to) return Task.CompletedTask;
        var list = _configs.ToList();
        var item = list[from];
        list.RemoveAt(from);
        list.Insert(to, item);
        return SaveAsync(list, ct);
    }

    /// <summary>
    /// Shows or hides a channel on the map at once (it never reaches the mesh, so no Save step). Saves the current list and
    /// raises the normal change events; an unknown name or no change does nothing.
    /// </summary>
    public Task SetShowOnMapAsync(string name, bool show, CancellationToken ct = default)
    {
        var i = _configs.ToList().FindIndex(c => c.Name == name);
        if (i < 0 || _configs[i].ShowOnMap == show) return Task.CompletedTask;
        var list = _configs.ToList();
        list[i] = list[i] with { ShowOnMap = show };
        return SaveLocalChoiceAsync(list, ct);
    }

    /// <summary>The map's "Show all": every channel shown. Does nothing when none is hidden.</summary>
    public Task ShowAllOnMapAsync(CancellationToken ct = default)
        => _configs.All(c => c.ShowOnMap) ? Task.CompletedTask : SaveLocalChoiceAsync(_configs.Select(c => c with { ShowOnMap = true }).ToList(), ct);

    /// <summary>
    /// Turns loading a channel's stored history on or off at once (it never reaches the mesh, so no Save step), with the
    /// starting point <paramref name="fromMs"/> (relay time; null clears it). Saves the current list and raises the normal
    /// change events; an unknown name or no change does nothing. <see cref="HistoryChoiceService"/> decides the starting point.
    /// </summary>
    public Task SetHistoryChoiceAsync(string name, bool load, long? fromMs, CancellationToken ct = default)
    {
        var i = _configs.ToList().FindIndex(c => c.Name == name);
        if (i < 0 || (_configs[i].LoadHistory == load && _configs[i].HistoryFromMs == fromMs)) return Task.CompletedTask;
        var list = _configs.ToList();
        list[i] = list[i] with { LoadHistory = load, HistoryFromMs = fromMs };
        return SaveLocalChoiceAsync(list, ct);
    }

    /// <summary>
    /// The history choice a draft (editor, reorder) should save: always the stored one, because the switch is never part of a
    /// draft and may have been flipped while the page was open. A channel with no stored record keeps the draft's.
    /// </summary>
    public static ChannelConfig MergeHistory(ChannelConfig draft, ChannelConfig? stored)
        => stored is null ? draft : draft with { LoadHistory = stored.LoadHistory, HistoryFromMs = stored.HistoryFromMs };

    /// <summary>Saves a channel's notifications key at once (null or empty clears it). An unknown name or no change does nothing.</summary>
    public Task SetPushKeyAsync(string name, string? pushKey, CancellationToken ct = default)
    {
        var key = string.IsNullOrWhiteSpace(pushKey) ? null : pushKey.Trim();
        var i = _configs.ToList().FindIndex(c => c.Name == name);
        if (i < 0 || _configs[i].PushKey == key) return Task.CompletedTask;
        var list = _configs.ToList();
        list[i] = list[i] with { PushKey = key };
        return SaveLocalChoiceAsync(list, ct);
    }

    /// <summary>
    /// The notification choice a draft (editor, reorder) should save: always the stored one, as for <see cref="MergeHistory"/>.
    /// </summary>
    public static ChannelConfig MergeNotify(ChannelConfig draft, ChannelConfig? stored)
        => stored is null ? draft : draft with { Notify = stored.Notify, PushKey = stored.PushKey };

    /// <summary>
    /// The record the editor's Save writes over <paramref name="stored"/>: the draft, with what is never part of it (the
    /// history and notification choices) taken from the stored record.
    /// </summary>
    public static ChannelConfig MergeStored(ChannelConfig draft, ChannelConfig? stored)
        => MergeNotify(MergeHistory(draft, stored), stored);

    /// <summary>
    /// An invite for a channel already joined as offered, where there is nothing to review (notifications can't work here):
    /// saves its notifications key when the link has a new or another one, and returns true. Never removes a key and never
    /// touches the switch; any other difference is left to the join.
    /// </summary>
    public async Task<bool> AddPushKeyFromLinkAsync(ChannelConfig offered, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(offered);
        var name = offered.Name.Trim();
        if (string.IsNullOrEmpty(offered.PushKey) || Match(offered) != ChannelMatch.Joined || Find(name)!.PushKey == offered.PushKey) return false;
        await SetPushKeyAsync(name, offered.PushKey, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>A map flag, history switch or notification choice is only a local choice: when storage is full or blocked it still applies, for this visit.</summary>
    private async Task SaveLocalChoiceAsync(List<ChannelConfig> list, CancellationToken ct)
    {
        try { await SaveAsync(list, ct).ConfigureAwait(false); }
        catch (JSException ex)
        {
            _logger.LogWarning(ex, "Could not save a local channel choice (map or history); it is kept for this visit only.");
            Apply(list, raise: false);
            OnChannelsChanged?.Invoke();
        }
    }

    /// <summary>
    /// The map flag a draft (editor, reorder) should save: the draft's own choice only when it changed since the draft was
    /// opened, otherwise the stored value, so a map checkbox toggled meanwhile is not reverted.
    /// </summary>
    public static bool MergeShowOnMap(bool draft, bool opened, bool stored) => draft != opened ? draft : stored;

    private static IReadOnlyList<MeshChannel> Expand(IEnumerable<ChannelConfig> configs)
        => configs.Select(c => MeshChannel.FromBase64(c.Name, c.Psk)).ToList();

    private Task? _loadTask;

    /// <summary>Loads the saved channels once; later calls wait for the same load (an invite link needs them first).</summary>
    public Task EnsureLoadedAsync() => _loadTask ??= LoadAsync();

    public async Task LoadAsync(CancellationToken ct = default)
    {
        try
        {
            var json = await _storage.GetItemAsync(StorageKey).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(json))
            {
                var list = JsonSerializer.Deserialize<List<ChannelConfig>>(json)?.Select(WithUsableNotify).ToList();
                if (list is { Count: > 0 } && list.All(c => TryValidate(c, out _)))
                {
                    Apply(Normalize(list), raise: false);
                    return;
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Stored channels were unreadable; using defaults");
        }
        Apply(DefaultConfigs(), raise: false);
    }

    public Task SaveAsync(IEnumerable<ChannelConfig> configs, CancellationToken ct = default) => SaveAsync(configs, null, ct);

    /// <param name="rename">For a channel renamed in this save: its old and new name. Raises <see cref="OnChannelRenamed"/>.</param>
    public Task SaveAsync(IEnumerable<ChannelConfig> configs, (string From, string To)? rename, CancellationToken ct = default)
        => SaveCoreAsync(configs, rename, ct);

    private async Task SaveCoreAsync(IEnumerable<ChannelConfig> configs, (string From, string To)? rename, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(configs);
        var list = Normalize(configs.Select(c => c with { Name = c.Name.Trim(), Psk = c.Psk?.Trim() ?? string.Empty }).ToList());
        if (list.Count == 0) throw new ArgumentException("At least one channel is required.", nameof(configs));
        foreach (var c in list)
        {
            if (!TryValidate(c, out var error)) throw new ArgumentException($"Channel '{c.Name}': {error}", nameof(configs));
        }
        ClearStartingPointsOfNewConversations(list, rename);
        await _storage.SetItemAsync(StorageKey, JsonSerializer.Serialize(list)).ConfigureAwait(false);
        Apply(list, raise: false);
        if (rename is { } r && r.From.Trim() != r.To.Trim() && list.Any(c => c.Name == r.To.Trim()))
            OnChannelRenamed?.Invoke(r.From.Trim(), r.To.Trim());
        OnChannelsChanged?.Invoke();
    }

    /// <summary>
    /// A rename or another key makes a new conversation on the relay (it is named by channel name and key), so the history
    /// starting point of the old one means nothing: cleared here for every channel whose name or key bytes differ from the
    /// previously saved record (the old name comes from <paramref name="rename"/>). <see cref="ChannelConfig.LoadHistory"/> stays.
    /// </summary>
    private void ClearStartingPointsOfNewConversations(List<ChannelConfig> list, (string From, string To)? rename)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var c = list[i];
            if (c.HistoryFromMs is null) continue;
            var oldName = rename is { } r && r.To.Trim() == c.Name ? r.From.Trim() : c.Name;
            var before = _configs.FirstOrDefault(x => x.Name == oldName);
            if (before is null) continue;
            if (oldName != c.Name || !KeyBytes(before.Psk).AsSpan().SequenceEqual(KeyBytes(c.Psk)))
                list[i] = c with { HistoryFromMs = null };
        }
    }

    // A bad notifications key is dropped by itself: it must not cost the saved channels. Without a key there is nothing to be
    // notified about, so a saved channel never comes up switched on (the editor does not save one that way either).
    private static ChannelConfig WithUsableNotify(ChannelConfig c)
        => c is null || PushProof.IsValidKey(c.PushKey) ? c! : c with { Notify = false, PushKey = null };

    /// <summary>
    /// Caps each precision for its key, keeps only the first broadcasting channel (a safety net: callers use
    /// <see cref="WithBroadcast"/>) and turns requests on for the broadcasting one (it always answers them).
    /// </summary>
    private static List<ChannelConfig> Normalize(List<ChannelConfig> list)
    {
        var seen = false;
        for (var i = 0; i < list.Count; i++)
        {
            var c = list[i];
            var broadcast = c.BroadcastPosition && !seen;
            seen |= broadcast;
            var requests = c.PositionRequests || broadcast;
            var bits = Services.PositionPrecision.Normalize(c.PositionPrecision, c.Psk);
            if (bits != c.PositionPrecision || broadcast != c.BroadcastPosition || requests != c.PositionRequests)
                list[i] = c with { PositionPrecision = bits, BroadcastPosition = broadcast, PositionRequests = requests };
        }
        return list;
    }

    /// <summary>How <paramref name="offered"/> compares with the saved channels (by name, then key bytes).</summary>
    public ChannelMatch Match(ChannelConfig offered) => Match(_configs, offered);

    public static ChannelMatch Match(IEnumerable<ChannelConfig> saved, ChannelConfig offered)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(offered);
        var name = offered.Name.Trim();
        var same = saved.FirstOrDefault(c => c.Name == name);
        if (same is null) return ChannelMatch.New;
        if (!KeyBytes(same.Psk).AsSpan().SequenceEqual(KeyBytes(offered.Psk))) return ChannelMatch.KeyDiffers;
        // What a link says about position is what goes on the wire for it, so compare those (a remembered precision while off does not count).
        return PositionPrecision.WireBits(same) == PositionPrecision.WireBits(offered) ? ChannelMatch.Joined : ChannelMatch.PositionDiffers;
    }

    /// <summary>
    /// What joining does to a saved channel: the link's key and position sharing replace the saved ones. Requests and
    /// precision come from the link (off when it carries none); broadcasting is never started by a link, kept while the
    /// link still shares, and ends when it turns sharing off. A link's notifications key replaces the saved one and a link
    /// without one keeps it; the switch stays. Name and slot stay; <see cref="SaveAsync(IEnumerable{ChannelConfig}, CancellationToken)"/> re-applies the key's precision cap.
    /// </summary>
    internal static ChannelConfig ApplyOffer(ChannelConfig saved, ChannelConfig offered)
    {
        var shares = offered.SharesPosition;
        return saved with
        {
            Psk = offered.Psk?.Trim() ?? string.Empty,
            PositionRequests = shares,
            BroadcastPosition = shares && saved.BroadcastPosition,
            // Off keeps what the channel remembered.
            PositionPrecision = shares ? offered.PositionPrecision : saved.PositionPrecision,
            PushKey = string.IsNullOrEmpty(offered.PushKey) ? saved.PushKey : offered.PushKey,
        };
    }

    /// <summary>
    /// Joins channels from an invite: a new name is added after the others (never made primary); a saved name takes the
    /// offered key; either way the link's position sharing is applied (<see cref="ApplyOffer"/>) and joining never makes a
    /// channel the broadcast channel. Nothing is saved when every channel is already joined as offered.
    /// </summary>
    public async Task JoinAsync(IEnumerable<ChannelConfig> channels, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var list = _configs.ToList();
        var changed = false;
        foreach (var c in channels)
        {
            var offered = c with { Name = c.Name.Trim(), Psk = c.Psk?.Trim() ?? string.Empty };
            switch (Match(list, offered))
            {
                case ChannelMatch.New:
                    list.Add(ApplyOffer(new ChannelConfig(offered.Name, offered.Psk), offered));
                    changed = true;
                    break;
                case ChannelMatch.KeyDiffers or ChannelMatch.PositionDiffers:
                    var at = list.FindIndex(x => x.Name == offered.Name);
                    list[at] = ApplyOffer(list[at], offered);
                    changed = true;
                    break;
            }
        }
        if (changed) await SaveAsync(list, ct).ConfigureAwait(false);
    }

    private static byte[] KeyBytes(string? psk)
    {
        try { return Convert.FromBase64String(psk?.Trim() ?? string.Empty); }
        catch (FormatException) { return []; }
    }

    public static bool TryValidate(ChannelConfig c, out string? error)
    {
        error = null;
        var name = c?.Name?.Trim();
        if (string.IsNullOrEmpty(name)) { error = "Name is required."; return false; }
        if (name.Length > MaxNameLength) { error = $"Name must be at most {MaxNameLength} characters."; return false; }
        if (name.IndexOfAny(['/', '#', '+']) >= 0) { error = "Name must not contain '/', '#' or '+'."; return false; }
        if (!string.IsNullOrEmpty(c!.PushKey) && !PushProof.IsValidKey(c.PushKey))
        {
            error = $"The notifications key must be {PushProof.MinKeyLength} to {PushProof.MaxKeyLength} letters, digits, '-' or '_'.";
            return false;
        }

        var psk = c!.Psk?.Trim() ?? string.Empty;
        if (psk.Length == 0) return true;
        try
        {
            var bytes = Convert.FromBase64String(psk);
            if (bytes.Length is 0 or 1 or 16 or 32) return true;
            error = "PSK must decode to 0, 1, 16 or 32 bytes.";
        }
        catch (FormatException)
        {
            error = "PSK is not valid base64.";
        }
        return false;
    }

    private void Apply(IReadOnlyList<ChannelConfig> list, bool raise)
    {
        _configs = list;
        _channels = Expand(list);
        if (raise) OnChannelsChanged?.Invoke();
    }
}
