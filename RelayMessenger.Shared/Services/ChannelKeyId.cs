using System.Buffers.Binary;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// A channel's identity beside its name: the first 16 hex characters of
/// <c>SHA-256(name length (4 bytes, big-endian) ‖ UTF-8 name ‖ expanded PSK)</c>, the construction of Meshtastic Android's
/// <c>ChannelIdentity.token</c> (docs/relay-services-plan.md §2 History, "Channel identity"). One-way and truncated, so it
/// never reveals the key. The client computes it; Relay Services compares it and, for Push, recomputes it from an uploaded key.
/// </summary>
public static class ChannelKeyId
{
    /// <summary>Hex characters kept (64 bits).</summary>
    public const int Length = 16;

    /// <summary>The key id of <paramref name="name"/> with this expanded PSK (16 or 32 bytes; empty for a channel with no encryption).</summary>
    public static string Compute(string name, ReadOnlySpan<byte> expandedPsk)
    {
        ArgumentNullException.ThrowIfNull(name);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var input = new byte[4 + nameBytes.Length + expandedPsk.Length];
        BinaryPrimitives.WriteInt32BigEndian(input, nameBytes.Length);
        nameBytes.CopyTo(input, 4);
        expandedPsk.CopyTo(input.AsSpan(4 + nameBytes.Length));
        var digest = new Sha256Digest();
        digest.BlockUpdate(input, 0, input.Length);
        var hash = new byte[32];
        digest.DoFinal(hash, 0);
        return Convert.ToHexStringLower(hash)[..Length];
    }

    /// <summary>
    /// The key id of <paramref name="name"/> without encryption (an empty expanded PSK: <c>AA==</c>, or an empty PSK on a
    /// primary channel; docs/relay-services-plan.md §0). Services refuse such a channel without ever seeing a key.
    /// </summary>
    public static string Keyless(string name) => Compute(name, []);

    /// <summary>True for exactly <see cref="Length"/> lowercase hex characters.</summary>
    public static bool IsValid(string? keyId)
        => keyId is { Length: Length } && keyId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
