using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services.Mesh;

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
}

/// <summary>
/// A user-configured channel. <paramref name="Psk"/> is base64 ("AQ==" = default key, "" = no encryption).
/// <paramref name="PositionPrecision"/> is the channel's remembered precision preference (bits 10..19, or 32 = precise; see
/// <see cref="Services.PositionPrecision"/>), kept even while our position does not go out here. <paramref name="SharesPosition"/>
/// marks the one channel (at most one) that carries our position; only its precision is used on the wire.
/// </summary>
public sealed record ChannelConfig(string Name, string Psk, int PositionPrecision = Services.PositionPrecision.DefaultBits, bool SharesPosition = false);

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

    /// <summary>The Meshtastic default key (index 1), as used by LongFast.</summary>
    public const string DefaultPsk = "AQ==";

    private static List<ChannelConfig> BuiltInConfigs() => [new ChannelConfig("Default", DefaultPsk, Services.PositionPrecision.DefaultBits, SharesPosition: false)];

    /// <summary>
    /// The channel a browser starts with: the operator's <c>DefaultChannel</c> (a name longer than <see cref="MaxNameLength"/> is
    /// cut to fit; any other invalid entry is logged and ignored), or
    /// a channel named "Default" on the default key when none is set or it is not usable. Position sharing is off either way unless the operator sets it.
    /// </summary>
    private List<ChannelConfig> DefaultConfigs()
    {
        if (string.IsNullOrWhiteSpace(_options.Name)) return BuiltInConfigs();
        var c = new ChannelConfig(FitName(_options.Name.Trim()), _options.Psk?.Trim() ?? "", _options.PositionPrecision ?? Services.PositionPrecision.DefaultBits, _options.SharesPosition);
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

    /// <summary>Index of the channel our position goes out on, or null when none shares it.</summary>
    public int? PositionIndex
    {
        get
        {
            for (var i = 0; i < _configs.Count; i++) if (_configs[i].SharesPosition) return i;
            return null;
        }
    }

    /// <summary>The channel our position goes out on, or null.</summary>
    public ChannelConfig? PositionChannel => PositionIndex is { } i ? _configs[i] : null;

    /// <summary>
    /// The list with channel <paramref name="index"/> carrying our position (and so no other one), or none when
    /// <paramref name="index"/> is null. Each channel keeps its precision preference.
    /// </summary>
    public static List<ChannelConfig> WithPosition(IReadOnlyList<ChannelConfig> list, int? index)
        => list.Select((c, i) => c.SharesPosition == (i == index) ? c : c with { SharesPosition = i == index }).ToList();

    /// <summary>Makes <paramref name="index"/> the position channel (turning the other off); null: none. Precision is never changed.</summary>
    public Task SetPositionAsync(int? index, CancellationToken ct = default)
    {
        if (index is { } i && (i < 0 || i >= _configs.Count)) throw new ArgumentOutOfRangeException(nameof(index));
        return SaveAsync(WithPosition(_configs, index), ct);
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
                var list = JsonSerializer.Deserialize<List<ChannelConfig>>(json);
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

    public async Task SaveAsync(IEnumerable<ChannelConfig> configs, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(configs);
        var list = Normalize(configs.Select(c => new ChannelConfig(c.Name.Trim(), c.Psk?.Trim() ?? string.Empty, c.PositionPrecision, c.SharesPosition)).ToList());
        if (list.Count == 0) throw new ArgumentException("At least one channel is required.", nameof(configs));
        foreach (var c in list)
        {
            if (!TryValidate(c, out var error)) throw new ArgumentException($"Channel '{c.Name}': {error}", nameof(configs));
        }
        await _storage.SetItemAsync(StorageKey, JsonSerializer.Serialize(list)).ConfigureAwait(false);
        Apply(list, raise: true);
    }

    /// <summary>Caps each precision preference for its key and keeps only the first channel that shares position (a safety net: callers use <see cref="WithPosition"/>).</summary>
    private static List<ChannelConfig> Normalize(List<ChannelConfig> list)
    {
        var seen = false;
        for (var i = 0; i < list.Count; i++)
        {
            var c = list[i];
            var shares = c.SharesPosition && !seen;
            seen |= shares;
            var bits = Services.PositionPrecision.Normalize(c.PositionPrecision, c.Psk);
            if (bits != c.PositionPrecision || shares != c.SharesPosition) list[i] = c with { PositionPrecision = bits, SharesPosition = shares };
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
        return KeyBytes(same.Psk).AsSpan().SequenceEqual(KeyBytes(offered.Psk)) ? ChannelMatch.Joined : ChannelMatch.KeyDiffers;
    }

    /// <summary>
    /// Joins channels from an invite: a new name is added after the others (never made primary); a saved name takes the
    /// offered key. Nothing is saved when every channel is already joined.
    /// </summary>
    public async Task JoinAsync(IEnumerable<ChannelConfig> channels, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var list = _configs.ToList();
        var changed = false;
        foreach (var c in channels)
        {
            var item = new ChannelConfig(c.Name.Trim(), c.Psk?.Trim() ?? string.Empty); // joined channels never share our position (default precision)
            switch (Match(list, item))
            {
                case ChannelMatch.New:
                    list.Add(item);
                    changed = true;
                    break;
                case ChannelMatch.KeyDiffers:
                    var at = list.FindIndex(x => x.Name == item.Name);
                    list[at] = item with { PositionPrecision = list[at].PositionPrecision, SharesPosition = list[at].SharesPosition }; // keeps its choices; SaveAsync re-applies the cap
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
