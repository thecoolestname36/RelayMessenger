namespace RelayMessenger.Shared.Services;

/// <summary>
/// The identity of a channel's Broadcast side beside its name (docs/no-server-keys-plan.md §2.1, §2.3): its public signing key, 64
/// lower-case hex. Every member derives the key pair from the channel's PSK; a server sees only this public half, which opens
/// no message. The Broadcast side of a channel with no key has no key pair and the id <see cref="Keyless"/>. A channel id
/// (<see cref="DirectChannel"/>) has the same text form and is read with the same methods.
/// </summary>
public static class ChannelKeyId
{
    /// <summary>Hex characters: a 32-byte Ed25519 public key.</summary>
    public const int Length = 64;

    /// <summary>The key id of a channel without encryption: 64 zeros, which is not a valid key.</summary>
    public const string Keyless = "0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>The key id of a public key (32 bytes). Throws for another length.</summary>
    public static string FromPublicKey(ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.Length != ChannelSignature.PublicKeyLength) throw new ArgumentException("A public key is 32 bytes.", nameof(publicKey));
        return Convert.ToHexStringLower(publicKey);
    }

    /// <summary>True for exactly <see cref="Length"/> lower-case hex characters (the text form; <see cref="Keyless"/> included).</summary>
    public static bool IsValid(string? text) => ConversationId.IsLowerHex(text);

    /// <summary>
    /// The public key of a key id: false for <see cref="Keyless"/>, a malformed text, or a key that is not a valid Ed25519
    /// public key (<see cref="ChannelSignature.IsValidPublicKey"/>). Never throws.
    /// </summary>
    public static bool TryGetPublicKey(string? text, out byte[] key)
    {
        key = [];
        if (!IsValid(text) || text == Keyless) return false;
        var bytes = Convert.FromHexString(text!);
        if (!ChannelSignature.IsValidPublicKey(bytes)) return false;
        key = bytes;
        return true;
    }
}
