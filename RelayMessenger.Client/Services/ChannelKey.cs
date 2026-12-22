using RelayMessenger.Client.Services.Mesh;

namespace RelayMessenger.Client.Services;

/// <summary>Who can read a channel, by its key.</summary>
public enum ChannelKeyKind
{
    /// <summary>No key: not encrypted.</summary>
    None,
    /// <summary>One of Meshtastic's published keys (the default key with any last byte): anyone can read it.</summary>
    Public,
    /// <summary>A key of the channel's own.</summary>
    Secret,
    /// <summary>Not base64.</summary>
    Invalid,
}

/// <summary>What a channel's key (base64, as configured) is worth: the one place that says so.</summary>
public static class ChannelKey
{
    /// <summary>
    /// Judged by the key that encrypts, not by how it is written: the default key is public as the short "AQ==" and typed out in
    /// full, as Relay Services judge it (<see cref="RelayMessenger.Shared.Services.PublicChannelKeys"/>).
    /// </summary>
    public static ChannelKeyKind KindOf(string? psk)
    {
        byte[] key;
        try { key = MeshCrypto.ExpandPsk(psk ?? string.Empty); }
        catch (FormatException) { return ChannelKeyKind.Invalid; }
        if (key.Length == 0) return ChannelKeyKind.None;
        var published = MeshCrypto.DefaultPsk.AsSpan();
        return key.Length == published.Length && key.AsSpan(0, key.Length - 1).SequenceEqual(published[..^1]) ? ChannelKeyKind.Public : ChannelKeyKind.Secret;
    }

    /// <summary>The key in a few words, for the channel list and editor.</summary>
    public static string Describe(string? psk) => KindOf(psk) switch
    {
        ChannelKeyKind.None => "No encryption",
        ChannelKeyKind.Invalid => "Invalid key",
        ChannelKeyKind.Public => MeshCrypto.ExpandPsk(psk!).AsSpan().SequenceEqual(MeshCrypto.DefaultPsk) ? "Default key" : "Simple key",
        _ => Convert.FromBase64String(psk!.Trim()).Length switch { 16 => "AES-128 key", 32 => "AES-256 key", _ => "Custom key" },
    };
}
