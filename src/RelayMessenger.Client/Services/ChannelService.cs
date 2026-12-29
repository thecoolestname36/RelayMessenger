using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>How an offered channel (an invite link) compares with the saved ones.</summary>
public enum ChannelMatch
{
    /// <summary>No saved channel has this name.</summary>
    New,
    /// <summary>The same name and key is already saved.</summary>
    Joined,
    /// <summary>A saved channel has this name with another key: another channel, and names are unique on a device.</summary>
    KeyDiffers,
}

/// <summary>
/// A user-configured channel. <paramref name="Psk"/> is base64 ("AQ==" = default key, "" = no encryption).
/// <paramref name="PositionPrecision"/> is the channel's precision (bits 10..19, or 32 = precise; see
/// <see cref="Services.PositionPrecision"/>), remembered even while both position switches are off, and used by both.
/// <paramref name="BroadcastPosition"/> marks the one channel (at most one) our position is broadcast on;
/// <paramref name="PositionRequests"/> lets this channel answer position requests (any number of channels), which it does only while
/// the member sends on Broadcast there (<see cref="AnswersRequests"/>). A broadcasting channel always answers requests too
/// (<see cref="ChannelService"/> keeps that true when it saves).
/// <paramref name="ShowOnMap"/> shows this channel's nodes and waypoints on the map (default on). A local choice: invite links never carry it.
/// <paramref name="Notify"/> is this device's notifications switch (default off; a link's <c>notify=1</c> only has the app ask).
/// It is not part of <see cref="ChannelMatch"/> or of the conversation id.
/// <paramref name="RadiosNoteHidden"/>: the user dismissed the line that radios do not get what they write here. A local choice as well.
/// <paramref name="LinkStamps"/>: from the links this device opened to the channel, from when each gives its history
/// (<see cref="History.LinkStamps"/>). <see cref="History.HistorySync"/> shows them to the server; they are never handed on.
/// <para>
/// <paramref name="Number"/> is the channel's number, 0 to 7, Meshtastic's eight places, or null (docs/conversation-modes-plan.md
/// §4.2). It is the channel's, not this device's, and two channels may have the same one: it is in no packet. Only a channel with a
/// number can broadcast, and where this relay asks for an approval the number is the approval's. <paramref name="Mode"/> is how this member
/// chose to send here; it says nothing about anybody else, nor about what is received. What counts is <see cref="SendsAs"/>. Saved channels always have a mode: a list without one is unreadable.
/// </para>
/// </summary>
public sealed record ChannelConfig(string Name, string Psk, int PositionPrecision = Services.PositionPrecision.DefaultBits,
    bool BroadcastPosition = false, bool PositionRequests = false, bool ShowOnMap = true, bool Notify = false,
    int? Number = null, [property: JsonRequired] DeliveryMode Mode = DeliveryMode.Direct, bool RadiosNoteHidden = false,
    string? LinkStamps = null)
{
    /// <summary>Position requests are answered here: switched on, and the member sends on Broadcast. In a Direct channel nobody asks.</summary>
    [JsonIgnore]
    public bool AnswersRequests => PositionRequests && SendsAs == DeliveryMode.Broadcast;

    /// <summary>This channel may carry our position: by itself, or as the answer to a request.</summary>
    [JsonIgnore]
    public bool SharesPosition => BroadcastPosition || AnswersRequests;

    /// <summary>
    /// How the member sends here: on Broadcast only when they chose it and the channel has a number, else Direct. Whether that may go on the
    /// air is another question where this relay asks for an approval (<see cref="MessageRouterService.SendsAs"/>).
    /// </summary>
    [JsonIgnore]
    public DeliveryMode SendsAs => Mode == DeliveryMode.Broadcast && Number is not null ? DeliveryMode.Broadcast : DeliveryMode.Direct;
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

    /// <summary>The channels by number, then by name. Those without a number, which are Direct only, stand after the others.</summary>
    public IReadOnlyList<ChannelConfig> ByNumber
        => _configs.OrderBy(c => c.Number ?? int.MaxValue).ThenBy(c => c.Name, StringComparer.Ordinal).ToList();

    /// <summary>The channel with the lowest number (by name where two share it); null while none has a number.</summary>
    public ChannelConfig? Primary => ByNumber.FirstOrDefault(c => c.Number is not null);

    /// <summary>The highest channel number (<see cref="ChannelConfig.Number"/>).</summary>
    public const int MaxNumber = ServicesLimits.MaxChannelNumber;

    /// <summary>The number to offer for a channel that has none: the first no channel on this device has, or the last one when all are taken (numbers can be shared).</summary>
    public int FirstFreeNumber => Enumerable.Range(0, MaxNumber + 1).Where(n => _configs.All(c => c.Number != n)).Append(MaxNumber).First();

    public event Action? OnChannelsChanged;

    /// <summary>
    /// A channel (its name) was replaced by another one of the same name (<see cref="JoinAsync"/>), raised after the save and
    /// before <see cref="OnChannelsChanged"/>: what is kept by that name belongs to the channel that is gone.
    /// </summary>
    public event Action<string>? OnChannelReplaced;

    /// <summary>The Meshtastic default key (index 1), as used by LongFast.</summary>
    public const string DefaultPsk = "AQ==";

    private static List<ChannelConfig> BuiltInConfigs() => [new ChannelConfig("Default", DefaultPsk, Services.PositionPrecision.DefaultBits)];

    /// <summary>
    /// The channel a browser starts with: the operator's <c>DefaultChannel</c> (a name longer than <see cref="MaxNameBytes"/> is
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

    /// <summary>Meshtastic's channel name limit in UTF-8 bytes (<c>ChannelSettings.name max_size:12</c>, one of which ends the string).</summary>
    public const int MaxNameBytes = 11;

    /// <summary>
    /// An operator's starting channel name cut to <see cref="MaxNameBytes"/>: every later save checks all channels, so a longer
    /// one would make adding or joining channels fail.
    /// </summary>
    private string FitName(string name)
    {
        var cut = Utf8Text.Cut(name, MaxNameBytes);
        if (cut != name.Trim()) _logger.LogWarning("DefaultChannel name '{Name}' is longer than {Max} bytes; using '{Cut}'", name, MaxNameBytes, cut);
        return cut;
    }

    /// <summary>The channel our position is broadcast on, or null.</summary>
    public ChannelConfig? BroadcastChannel => _configs.FirstOrDefault(c => c.BroadcastPosition);

    /// <summary>True when any channel may carry our position (<see cref="ChannelConfig.SharesPosition"/>).</summary>
    public bool AnySharesPosition => _configs.Any(c => c.SharesPosition);

    /// <summary>The saved channel named <paramref name="name"/> (exact), or null.</summary>
    public ChannelConfig? Find(string? name) => name is null ? null : _configs.FirstOrDefault(c => c.Name == name);

    /// <summary>
    /// The list with the channel <paramref name="name"/> broadcasting our position (and so no other one), or none when
    /// <paramref name="name"/> is null. The new broadcast channel answers requests too. The one that had it goes on
    /// answering them where the member sends on Broadcast; in a Direct channel that switch does not show, so it goes off as well.
    /// Every other channel keeps its request setting, and all keep their precision.
    /// </summary>
    public static List<ChannelConfig> WithBroadcast(IReadOnlyList<ChannelConfig> list, string? name)
        => list.Select(c => c.Name == name
            ? c with { BroadcastPosition = true, PositionRequests = true }
            : c.BroadcastPosition ? c with { BroadcastPosition = false, PositionRequests = c.AnswersRequests } : c).ToList();

    /// <summary>Broadcasts our position on the channel <paramref name="name"/> and on no other; null: on none. Precision is never changed.</summary>
    public Task SetBroadcastAsync(string? name, CancellationToken ct = default)
    {
        if (name is not null && Find(name) is null) throw new ArgumentException($"Unknown channel '{name}'.", nameof(name));
        return SaveAsync(WithBroadcast(_configs, name), ct);
    }

    // ---- How this member sends in a channel ----

    /// <summary>
    /// The member chooses how they send in a channel, at once: Direct or Broadcast. The choice stays with the channel; without a
    /// number it sends Direct all the same (<see cref="ChannelConfig.SendsAs"/>). An unknown name or no change does nothing.
    /// </summary>
    public Task SetModeAsync(string name, DeliveryMode mode, CancellationToken ct = default) => ChangeAsync(name,
        c => c with { Mode = mode, RadiosNoteHidden = c.RadiosNoteHidden && mode == DeliveryMode.Direct }, ct); // once on Broadcast, it is news again

    /// <summary>The user dismissed the line that radios do not get what they write in this channel.</summary>
    public Task HideRadiosNoteAsync(string name, CancellationToken ct = default) => ChangeAsync(name, c => c with { RadiosNoteHidden = true }, ct);

    /// <summary>
    /// Gives a channel its number, or takes it away (null). The one place a number changes once the channel is there: it comes with
    /// the link (<see cref="JoinAsync"/>), else from the member who chooses Broadcast, and from the approval where this relay asks for one.
    /// Whatever other channel has it, too, keeps it. A number for a channel the member sends on Broadcast in puts it on the air, as choosing
    /// Broadcast does where it has one (<see cref="SetModeAsync"/>): the line that radios do not get what is written there is news again.
    /// </summary>
    public Task SetNumberAsync(string name, int? number, CancellationToken ct = default)
    {
        if (!IsNumber(number)) throw new ArgumentOutOfRangeException(nameof(number));
        return ChangeAsync(name, c => c with { Number = number, RadiosNoteHidden = c.RadiosNoteHidden && !(number is not null && c.Mode == DeliveryMode.Broadcast) }, ct);
    }

    private static bool IsNumber(int? number) => number is null or (>= 0 and <= MaxNumber);

    /// <summary>
    /// Shows or hides a channel on the map at once (it never reaches the mesh, so no Save step). Saves the current list and
    /// raises the normal change events; an unknown name or no change does nothing.
    /// </summary>
    public Task SetShowOnMapAsync(string name, bool show, CancellationToken ct = default) => ChangeAsync(name, c => c with { ShowOnMap = show }, ct);

    /// <summary>The map's "Show all": every channel shown. Does nothing when none is hidden.</summary>
    public Task ShowAllOnMapAsync(CancellationToken ct = default)
        => _configs.All(c => c.ShowOnMap) ? Task.CompletedTask : SaveLocalChoiceAsync(_configs.Select(c => c with { ShowOnMap = true }).ToList(), ct);

    /// <summary>Saves a channel's notifications switch at once (it never reaches the mesh). An unknown name or no change does nothing.</summary>
    public Task SetNotifyAsync(string name, bool notify, CancellationToken ct = default) => ChangeAsync(name, c => c with { Notify = notify }, ct);

    /// <summary>The server gave us our own stamp for a channel: what is left of the links it was opened with (<see cref="History.LinkStamps.After"/>).</summary>
    public Task SettleLinksAsync(string name, HistoryStamp own, CancellationToken ct = default)
        => ChangeAsync(name, c => c with { LinkStamps = History.LinkStamps.After(c.LinkStamps, own) }, ct);

    /// <summary>
    /// What the editor's Save writes: the channel as it is saved now, with the draft's position controls and map flag. Everything
    /// else acts at once and is never part of a draft: how the member sends, the number and the notifications switch may
    /// have changed while the page was open.
    /// </summary>
    public static ChannelConfig MergeStored(ChannelConfig draft, ChannelConfig stored) => stored with
    {
        PositionPrecision = draft.PositionPrecision,
        BroadcastPosition = draft.BroadcastPosition,
        PositionRequests = draft.PositionRequests,
        ShowOnMap = draft.ShowOnMap,
    };

    /// <summary>One channel's local choice, applied and saved at once; an unknown name or no change does nothing.</summary>
    private Task ChangeAsync(string name, Func<ChannelConfig, ChannelConfig> change, CancellationToken ct)
    {
        var list = _configs.Select(c => c.Name == name ? change(c) : c).ToList();
        return list.SequenceEqual(_configs) ? Task.CompletedTask : SaveLocalChoiceAsync(list, ct);
    }

    /// <summary>How the member sends, a map flag, the history and notification switches are only local choices: when storage is full or blocked they still apply, for this visit.</summary>
    private async Task SaveLocalChoiceAsync(List<ChannelConfig> list, CancellationToken ct)
    {
        try { await SaveAsync(list, ct).ConfigureAwait(false); }
        catch (JSException ex)
        {
            _logger.LogWarning(ex, "Could not save a local channel choice; it is kept for this visit only.");
            Apply(list, raise: false);
            OnChannelsChanged?.Invoke();
        }
    }

    /// <summary>
    /// The map flag a draft (the editor) should save: the draft's own choice only when it changed since the draft was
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
                var list = JsonSerializer.Deserialize<List<ChannelConfig>>(json, AppJson.Plain)?.ToList();
                if (list is { Count: > 0 } && ProblemOf(list) is null)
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

    public Task SaveAsync(IEnumerable<ChannelConfig> configs, CancellationToken ct = default) => SaveAsync(configs, [], ct);

    private async Task SaveAsync(IEnumerable<ChannelConfig> configs, IReadOnlyList<string> replaced, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(configs);
        var list = Normalize(configs.Select(Trimmed).ToList());
        if (list.Count == 0) throw new ArgumentException("At least one channel is required.", nameof(configs));
        if (ProblemOf(list) is { } problem) throw new ArgumentException(problem, nameof(configs));
        await _storage.SetItemAsync(StorageKey, JsonSerializer.Serialize(list)).ConfigureAwait(false);
        Apply(list, raise: false);
        foreach (var name in replaced) OnChannelReplaced?.Invoke(name);
        OnChannelsChanged?.Invoke();
    }

    /// <summary>What makes a list of channels unusable, or null: each must be valid, and names are unique on a device (threads are kept by them).</summary>
    private static string? ProblemOf(IReadOnlyList<ChannelConfig> list)
    {
        foreach (var c in list)
            if (!TryValidate(c, out var error)) return $"Channel '{c?.Name}': {error}";
        return list.GroupBy(c => c.Name).FirstOrDefault(g => g.Count() > 1) is { Key: var twice } ? $"There are two channels named '{twice}'." : null;
    }

    private static ChannelConfig Trimmed(ChannelConfig c) => c with { Name = c.Name.Trim(), Psk = c.Psk?.Trim() ?? string.Empty };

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

    /// <summary>How <paramref name="offered"/> compares with the saved channels: by name, then by key.</summary>
    public ChannelMatch Match(ChannelConfig offered) => Match(_configs, offered);

    public static ChannelMatch Match(IEnumerable<ChannelConfig> saved, ChannelConfig offered)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(offered);
        var name = offered.Name.Trim();
        var same = saved.FirstOrDefault(c => c.Name == name);
        return same is null ? ChannelMatch.New
            : KeyBytes(same.Psk).AsSpan().SequenceEqual(KeyBytes(offered.Psk)) ? ChannelMatch.Joined : ChannelMatch.KeyDiffers;
    }

    /// <summary>
    /// The channel a link makes: its name, key and number, sending Direct as every channel at first. Nothing of our position is shared
    /// there until the user turns it on, whatever the link asks for; only its precision is taken over, for when they do.
    /// <see cref="SaveAsync(IEnumerable{ChannelConfig}, CancellationToken)"/> applies the key's precision cap.
    /// </summary>
    internal static ChannelConfig ApplyOffer(ChannelConfig offered)
    {
        var made = new ChannelConfig(offered.Name.Trim(), offered.Psk?.Trim() ?? string.Empty, Number: offered.Number, LinkStamps: offered.LinkStamps);
        return offered.BroadcastPosition || offered.PositionRequests ? made with { PositionPrecision = offered.PositionPrecision } : made;
    }

    /// <summary>
    /// Joins channels from a link (docs/conversation-modes-plan.md §4.2). One that is new here is added after the others
    /// (<see cref="ApplyOffer"/>), whatever other channel has its number. One that is here already, by name and key, stays as it is, but for the
    /// link's history, which may begin earlier than what this device has.
    /// A name that is here with another key stays, too, unless the user said yes to replacing it (<paramref name="replace"/>): then
    /// that channel goes and the link's takes its name (<see cref="OnChannelReplaced"/>). Saves nothing when nothing changes.
    /// </summary>
    public async Task JoinAsync(IEnumerable<ChannelConfig> channels, bool replace = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var list = _configs.ToList();
        var added = 0;
        var replaced = new List<string>();
        foreach (var offered in channels.Select(Trimmed))
        {
            var match = Match(list, offered);
            if (match == ChannelMatch.Joined && offered.LinkStamps is not null)
            {
                var here = list.FindIndex(c => c.Name == offered.Name);
                list[here] = list[here] with { LinkStamps = History.LinkStamps.With(list[here].LinkStamps, offered.LinkStamps) }; // beside one that still waits
                added++;
            }
            if (match == ChannelMatch.Joined || (match == ChannelMatch.KeyDiffers && !replace)) continue;
            if (list.RemoveAll(c => c.Name == offered.Name) > 0) replaced.Add(offered.Name);
            list.Add(ApplyOffer(offered));
            added++;
        }
        if (added > 0) await SaveAsync(list, replaced, ct).ConfigureAwait(false);
    }

    /// <summary>The key a PSK stands for: "AQ==" and the default key's 16 bytes are one, and so are no key and the key number 0.</summary>
    private static byte[] KeyBytes(string? psk)
    {
        try { return MeshCrypto.ExpandPsk(psk ?? string.Empty); }
        catch (FormatException) { return []; }
    }

    public static bool TryValidate(ChannelConfig c, out string? error)
    {
        error = null;
        var name = c?.Name?.Trim();
        if (string.IsNullOrEmpty(name)) { error = "Name is required."; return false; }
        if (name.Any(char.IsControl)) { error = "Name must be plain text on one line."; return false; }
        if (Utf8Text.ByteCount(name) > MaxNameBytes) { error = $"Name must be at most {MaxNameBytes} bytes (most letters take one, an emoji four)."; return false; }
        if (name.IndexOfAny(['/', '#', '+']) >= 0) { error = "Name must not contain '/', '#' or '+'."; return false; }
        if (!IsNumber(c!.Number) || !Enum.IsDefined(c.Mode)) { error = $"A channel's number is 0 to {MaxNumber}, or none."; return false; }
        var psk = c.Psk?.Trim() ?? string.Empty;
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
