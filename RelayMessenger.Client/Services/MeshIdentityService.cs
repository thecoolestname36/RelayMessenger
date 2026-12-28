using System.Text.Json;
using System.Security.Cryptography;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Loads/creates/persists this browser's Meshtastic node identity. The node number is never chosen: it is the CRC-32 of
/// the public key (<see cref="MeshNodeNumber.FromPublicKey"/>), as Meshtastic firmware 2.8 numbers nodes. So a new key
/// means a new node number, and restoring a saved private key restores the node number too (and the relay, which derives
/// the node from the key it verifies, sees the same identity it may have approved).
/// </summary>
public sealed class MeshIdentityService
{
    private const string StorageKey = "mesh_identity";

    /// <summary>
    /// The firmware's name limits, in UTF-8 bytes (<c>User.long_name</c> 40 and <c>short_name</c> 5, one of which ends the text).
    /// A radio drops the whole NodeInfo when a name does not fit, and our public key with it.
    /// </summary>
    public const int MaxLongNameBytes = 39;
    public const int MaxShortNameBytes = 4;

    private readonly IStorageInterop _storage;
    private readonly ILogger<MeshIdentityService> _logger;
    private readonly object _gate = new();
    private Task<MeshIdentity>? _loadTask;

    public MeshIdentityService(IStorageInterop storage, ILogger<MeshIdentityService> logger)
    {
        _storage = storage;
        _logger = logger;
    }

    public MeshIdentity? Current { get; private set; }

    private const string ParticipatingKey = "mesh_participating";
    // null result = the read failed: not cached, so the next call reads again.
    private Task<bool?>? _participatingRead;

    /// <summary>True once it is known that this identity has not been announced on the mesh yet (false while still unknown): the header shows a mark then.</summary>
    public bool NotAnnounced { get; private set; }

    public event Action? OnParticipatingChanged;

    /// <summary>
    /// Whether this identity takes part in the mesh: a NodeInfo of ours went out on <c>msh/</c>, so the mesh knows our name and key. Until
    /// then the app only listens there and tells nobody who we are. Saved, so a reload keeps it; new names do not reset it, a new key does.
    /// </summary>
    public async Task<bool> IsParticipatingAsync()
    {
        Task<bool?> read;
        lock (_gate) { read = _participatingRead ??= ReadParticipatingAsync(); }
        var participating = await read.ConfigureAwait(false);
        if (participating is { } known) return known;
        lock (_gate) { if (_participatingRead == read) _participatingRead = null; }
        return false;
    }

    private async Task<bool?> ReadParticipatingAsync()
    {
        bool participating;
        try { participating = await _storage.GetItemAsync(ParticipatingKey).ConfigureAwait(false) == "1"; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Unknown, not "no": no warning, and the next call reads again.
            _logger.LogWarning(ex, "Reading the participation flag failed");
            return null;
        }
        NotAnnounced = !participating;
        OnParticipatingChanged?.Invoke();
        return participating;
    }

    private const string ChannelNamesKey = "mesh_channel_names";

    /// <summary>
    /// The node and names last announced on each channel (saved once the relay had them), by the channel's id. A NodeInfo reaches only
    /// the channel it is sent on, so this tells where our current names, or our key, are still unknown. Empty when never, or unreadable.
    /// </summary>
    public async Task<Dictionary<string, string>> GetChannelNamesAsync()
    {
        try
        {
            if (await _storage.GetItemAsync(ChannelNamesKey).ConfigureAwait(false) is { Length: > 0 } json
                && JsonSerializer.Deserialize<Dictionary<string, string>>(json, AppJson.Plain) is { } saved) return saved;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Reading the names announced per channel failed"); }
        return [];
    }

    /// <summary>Saves what <see cref="GetChannelNamesAsync"/> reads. Never throws.</summary>
    public async Task SetChannelNamesAsync(IReadOnlyDictionary<string, string> names)
    {
        try { await _storage.SetItemAsync(ChannelNamesKey, JsonSerializer.Serialize(names, AppJson.Plain)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the names announced per channel failed"); }
    }

    /// <summary>Records that a NodeInfo of ours went out on the mesh.</summary>
    public async Task MarkParticipatingAsync()
    {
        if (!await IsParticipatingAsync().ConfigureAwait(false)) await SetParticipatingAsync(true).ConfigureAwait(false);
    }

    private async Task SetParticipatingAsync(bool participating)
    {
        lock (_gate) { _participatingRead = Task.FromResult<bool?>(participating); }
        NotAnnounced = !participating;
        OnParticipatingChanged?.Invoke();
        try { await _storage.SetItemAsync(ParticipatingKey, participating ? "1" : "0").ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the participation flag failed"); }
    }

    public event Action? OnIdentityChanged;

    private const string ContactTokenKey = "mesh_contact_token";
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private byte[]? _contactToken;

    /// <summary>
    /// This device's contact-link token (<see cref="ContactLink.TokenLength"/> random bytes): made on first use and saved on
    /// the device, apart from the identity record. It lets the first text of someone who opened our link in without a request.
    /// A new or imported key gets a new one. Never throws; when storage fails the token lasts for this visit.
    /// </summary>
    public async Task<byte[]> GetContactTokenAsync()
    {
        await _tokenGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_contactToken is { } known) return known.ToArray();
            try
            {
                var saved = await _storage.GetItemAsync(ContactTokenKey).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(saved) && Convert.FromBase64String(saved) is { Length: ContactLink.TokenLength } bytes)
                    return (_contactToken = bytes).ToArray();
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or Microsoft.JSInterop.JSException)
            {
                _logger.LogDebug(ex, "The saved contact token was unreadable; making a new one");
            }
            return (await MakeTokenAsync().ConfigureAwait(false)).ToArray();
        }
        finally { _tokenGate.Release(); }
    }

    /// <summary>Replaces the token ("New link"): links made with the old one then give a request.</summary>
    public async Task<byte[]> NewContactTokenAsync()
    {
        await _tokenGate.WaitAsync().ConfigureAwait(false);
        try { return (await MakeTokenAsync().ConfigureAwait(false)).ToArray(); }
        finally { _tokenGate.Release(); }
    }

    /// <summary>Whether <paramref name="candidate"/> is this device's token, compared in constant time.</summary>
    public async Task<bool> IsContactTokenAsync(byte[]? candidate)
        => candidate is not null && ContactLink.TokensEqual(await GetContactTokenAsync().ConfigureAwait(false), candidate);

    private async Task<byte[]> MakeTokenAsync()
    {
        var token = RandomNumberGenerator.GetBytes(ContactLink.TokenLength);
        _contactToken = token;
        try { await _storage.SetItemAsync(ContactTokenKey, Convert.ToBase64String(token)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is Microsoft.JSInterop.JSException)
        {
            _logger.LogDebug(ex, "Saving the contact token failed");
        }
        return token;
    }

    /// <summary>The saved form: the private key and the names. The public key and the node number follow from the private key.</summary>
    internal sealed record StoredIdentity(string LongName, string ShortName, string PrivateKey);

    public Task<MeshIdentity> GetAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return _loadTask ??= LoadOrCreateAsync();
        }
    }

    public async Task<MeshIdentity> RegenerateAsync(CancellationToken ct = default)
    {
        var identity = Generate();
        await PersistAsync(identity);
        await NewContactTokenAsync().ConfigureAwait(false);
        await SetParticipatingAsync(false).ConfigureAwait(false); // nobody on the mesh knows the new key
        SetCurrent(identity);
        return identity;
    }

    public async Task<MeshIdentity> UpdateNamesAsync(string longName, string shortName, CancellationToken ct = default)
    {
        var current = await GetAsync(ct).ConfigureAwait(false);
        longName = CheckName(longName, "Long name", MaxLongNameBytes);
        shortName = CheckName(shortName, "Short name", MaxShortNameBytes);

        var updated = current with { LongName = longName, ShortName = shortName };
        await PersistAsync(updated);
        SetCurrent(updated);
        return updated;
    }

    private static string CheckName(string? name, string what, int maxBytes)
    {
        name = name?.Trim() ?? string.Empty;
        if (name.Length == 0) throw new ArgumentException($"{what} is required.");
        if (name.Any(char.IsControl)) throw new ArgumentException($"{what} must be plain text on one line.");
        if (Utf8Text.ByteCount(name) > maxBytes) throw new ArgumentException($"{what} is too long: at most {maxBytes} bytes (most letters take one, an emoji four).");
        return name;
    }

    /// <summary>
    /// Uses a private key pasted by the user (base64, 32 bytes, as the Meshtastic apps show it). The public key and the
    /// node number follow from it (restoring a saved key restores the node); the names stay. Raises
    /// <see cref="OnIdentityChanged"/> (the connection restarts, so the relay sees the new key). Throws
    /// <see cref="ArgumentException"/> for a key that is not valid.
    /// </summary>
    public async Task<MeshIdentity> ImportPrivateKeyAsync(string base64PrivateKey, CancellationToken ct = default)
    {
        var current = await GetAsync(ct).ConfigureAwait(false);
        var updated = MeshIdentity.FromPrivateKey(ParsePrivateKey(base64PrivateKey), current.LongName, current.ShortName);
        if (!MeshNodeNumber.IsUsable(updated.NodeNum)) throw new ArgumentException("This key can't be used: its node number is reserved.", nameof(base64PrivateKey));
        await PersistAsync(updated).ConfigureAwait(false);
        await NewContactTokenAsync().ConfigureAwait(false);
        if (updated.NodeNum != current.NodeNum) await SetParticipatingAsync(false).ConfigureAwait(false); // as far as this device knows
        SetCurrent(updated);
        return updated;
    }

    /// <summary>Decodes a pasted private key: base64 of exactly 32 bytes, not all zero.</summary>
    public static byte[] ParsePrivateKey(string? base64)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String((base64 ?? string.Empty).Trim()); }
        catch (FormatException) { throw new ArgumentException("That is not a base64 key.", nameof(base64)); }
        if (bytes.Length != 32) throw new ArgumentException("A private key is 32 bytes (44 base64 characters).", nameof(base64));
        if (bytes.All(b => b == 0)) throw new ArgumentException("That key is all zeros.", nameof(base64));
        return bytes;
    }

    private async Task<MeshIdentity> LoadOrCreateAsync()
    {
        try
        {
            var json = await _storage.GetItemAsync(StorageKey).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(json))
            {
                var s = JsonSerializer.Deserialize<StoredIdentity>(json, AppJson.Plain);
                if (s is not null)
                {
                    var loaded = MeshIdentity.FromPrivateKey(ParsePrivateKey(s.PrivateKey),
                        Utf8Text.CutLine(s.LongName, MaxLongNameBytes), Utf8Text.CutLine(s.ShortName, MaxShortNameBytes));
                    if (MeshNodeNumber.IsUsable(loaded.NodeNum))
                    {
                        SetCurrent(loaded, raise: false);
                        return loaded;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            _logger.LogWarning(ex, "Stored mesh identity was unreadable; generating a new one");
        }

        var identity = Generate();
        try { await PersistAsync(identity).ConfigureAwait(false); }
        catch (Microsoft.JSInterop.JSException ex) { _logger.LogWarning(ex, "The new identity could not be saved; it lasts for this visit"); }
        SetCurrent(identity, raise: false);
        return identity;
    }

    private const string DefaultLongName = "Relay ";

    /// <summary>The names are still the ones the app made up ("Relay 63da"): the user has not said who they are.</summary>
    public static bool HasDefaultName(MeshIdentity id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return id.ShortName is { Length: 4 } hex && hex.All(char.IsAsciiHexDigitLower) && id.LongName == DefaultLongName + hex;
    }

    /// <summary>A short name for a long one: its first letters, or the first of each word; null when none fits.</summary>
    public static string? ShortNameFor(string longName)
    {
        ArgumentNullException.ThrowIfNull(longName);
        var words = longName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var from = words.Length < 2 ? longName : string.Concat(words.Select(w => System.Globalization.StringInfo.GetNextTextElement(w)));
        return Utf8Text.Cut(from, MaxShortNameBytes) is { Length: > 0 } name ? name : null;
    }

    private static MeshIdentity Generate()
    {
        MeshIdentity id;
        do id = MeshIdentity.FromPrivateKey(MeshCrypto.GenerateKeyPair().PrivateKey, string.Empty, string.Empty);
        while (!MeshNodeNumber.IsUsable(id.NodeNum)); // a reserved number (about 1 in a billion): another key

        var hex = $"{id.NodeNum:x8}"[^4..];
        return id with { LongName = DefaultLongName + hex, ShortName = hex };
    }

    private async Task PersistAsync(MeshIdentity id)
    {
        var json = JsonSerializer.Serialize(new StoredIdentity(id.LongName, id.ShortName, Convert.ToBase64String(id.PrivateKey)), AppJson.Plain);
        await _storage.SetItemAsync(StorageKey, json).ConfigureAwait(false);
    }

    private void SetCurrent(MeshIdentity id, bool raise = true)
    {
        Current = id;
        lock (_gate) { _loadTask = Task.FromResult(id); }
        if (raise) OnIdentityChanged?.Invoke();
    }
}
