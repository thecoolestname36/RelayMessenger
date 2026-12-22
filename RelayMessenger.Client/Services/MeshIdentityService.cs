using System.Text.Json;
using System.Security.Cryptography;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>Our names as the relay has them on a channel, and that relay's start (History's <c>epochMs</c> from Relay Services; null when unknown).</summary>
public sealed record ChannelNames(string Names, long? Epoch);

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
    // Serializes MarkParticipatingAsync so that only one caller sees the change from false to true (and announces).
    private readonly SemaphoreSlim _markGate = new(1, 1);

    /// <summary>True once it is known that this browser has not announced itself yet (false while still unknown): the header shows a warning then.</summary>
    public bool NotAnnounced { get; private set; }

    public event Action? OnParticipatingChanged;

    /// <summary>
    /// Whether this browser has taken part in the mesh yet: sent a message, a position or announced itself on purpose. Until
    /// then it only listens (no NodeInfo), so a browser that is just looking adds no noise to the network. Saved, so a
    /// reload keeps it; a new key or new names do not reset it.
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

    private const string LastAnnounceKey = "mesh_last_announce";

    /// <summary>When this browser last announced its NodeInfo (saved, so a reload knows); null when never, or unreadable.</summary>
    public async Task<DateTime?> GetLastAnnouncedAsync()
    {
        try
        {
            return long.TryParse(await _storage.GetItemAsync(LastAnnounceKey).ConfigureAwait(false), out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Reading the last announce time failed");
            return null;
        }
    }

    /// <summary>Saves when a NodeInfo announce was queued. Never throws.</summary>
    public async Task SetLastAnnouncedAsync(DateTime utc)
    {
        try { await _storage.SetItemAsync(LastAnnounceKey, new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds().ToString()).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the last announce time failed"); }
    }

    private const string ChannelNamesKey = "mesh_channel_names";

    /// <summary>
    /// The names last announced on each channel (saved once the relay had them), by the channel's id. A NodeInfo reaches only
    /// the channel it is sent on, so this tells where our current names are still unknown. Empty when never, or unreadable.
    /// </summary>
    public async Task<Dictionary<string, ChannelNames>> GetChannelNamesAsync()
    {
        try
        {
            if (await _storage.GetItemAsync(ChannelNamesKey).ConfigureAwait(false) is { Length: > 0 } json
                && JsonSerializer.Deserialize<Dictionary<string, ChannelNames>>(json) is { } saved) return saved;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Reading the names announced per channel failed"); }
        return [];
    }

    /// <summary>Saves what <see cref="GetChannelNamesAsync"/> reads. Never throws.</summary>
    public async Task SetChannelNamesAsync(IReadOnlyDictionary<string, ChannelNames> names)
    {
        try { await _storage.SetItemAsync(ChannelNamesKey, JsonSerializer.Serialize(names)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the names announced per channel failed"); }
    }

    /// <summary>Records that this browser now takes part in the mesh. True only for the first caller (it announces itself then), also when several send at once.</summary>
    public async Task<bool> MarkParticipatingAsync()
    {
        await _markGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (await IsParticipatingAsync().ConfigureAwait(false)) return false;
            lock (_gate) { _participatingRead = Task.FromResult<bool?>(true); }
        }
        finally { _markGate.Release(); }
        NotAnnounced = false;
        OnParticipatingChanged?.Invoke();
        try { await _storage.SetItemAsync(ParticipatingKey, "1").ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the participation flag failed"); }
        return true;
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
    private sealed record StoredIdentity(string LongName, string ShortName, string PrivateKey);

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
                var s = JsonSerializer.Deserialize<StoredIdentity>(json);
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

    private static MeshIdentity Generate()
    {
        MeshIdentity id;
        do id = MeshIdentity.FromPrivateKey(MeshCrypto.GenerateKeyPair().PrivateKey, string.Empty, string.Empty);
        while (!MeshNodeNumber.IsUsable(id.NodeNum)); // a reserved number (about 1 in a billion): another key

        var hex = $"{id.NodeNum:x8}"[^4..];
        return id with { LongName = "Relay " + hex, ShortName = hex };
    }

    private async Task PersistAsync(MeshIdentity id)
    {
        var json = JsonSerializer.Serialize(new StoredIdentity(id.LongName, id.ShortName, Convert.ToBase64String(id.PrivateKey)));
        await _storage.SetItemAsync(StorageKey, json).ConfigureAwait(false);
    }

    private void SetCurrent(MeshIdentity id, bool raise = true)
    {
        Current = id;
        lock (_gate) { _loadTask = Task.FromResult(id); }
        if (raise) OnIdentityChanged?.Invoke();
    }
}
