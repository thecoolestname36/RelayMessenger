using System.Buffers.Binary;
using System.Text;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace RelayMessenger.Server.Services.Push.Services;

/// <summary>A channel this service can read: its name and expanded AES key (Meshtastic rules), the hash on the wire, and the CTR transform.</summary>
public sealed class MeshChannelKey
{
    private static readonly byte[] DefaultPsk = Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901");

    private MeshChannelKey(string name, byte[] key)
    {
        Name = name;
        Key = key;
        byte h = 0;
        foreach (var b in Encoding.UTF8.GetBytes(name)) h ^= b;
        foreach (var b in key) h ^= b;
        Hash = h;
    }

    public string Name { get; }
    public byte Hash { get; }

    /// <summary>The expanded AES key (16 or 32 bytes).</summary>
    public byte[] Key { get; }

    /// <summary>
    /// The expanded key of a PSK as a channel holds it: a 1-byte PSK N (1-255) is the default key with its last byte raised by
    /// N-1; 16 and 32 bytes are used as they are. An empty array: no encryption (empty, or the single byte 0x00). Null: not a PSK.
    /// </summary>
    public static byte[]? Expand(ReadOnlySpan<byte> psk)
    {
        if (psk.Length == 0 || (psk.Length == 1 && psk[0] == 0)) return [];
        if (psk.Length == 1)
        {
            var key = (byte[])DefaultPsk.Clone();
            key[^1] = (byte)(key[^1] + psk[0] - 1);
            return key;
        }
        return psk.Length is 16 or 32 ? psk.ToArray() : null;
    }

    /// <summary>True for a default-derived key (the default key with any last byte): only approved users get its notifications.</summary>
    public static bool IsDefaultDerived(ReadOnlySpan<byte> expanded)
        => expanded.Length == DefaultPsk.Length && expanded[..^1].SequenceEqual(DefaultPsk.AsSpan(0, DefaultPsk.Length - 1));

    /// <summary>A channel key from an expanded key; null for no key (empty) or a length that is not 16 or 32.</summary>
    public static MeshChannelKey? FromExpanded(string name, byte[] expanded)
        => expanded.Length is 16 or 32 ? new MeshChannelKey(name, expanded) : null;

    /// <summary>Null for a PSK that is not base64 of 1, 16 or 32 bytes, or that means "no encryption".</summary>
    public static MeshChannelKey? From(string name, string? psk)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String((psk ?? "").Trim()); }
        catch (FormatException) { return null; }
        return Expand(bytes) is { Length: > 0 } expanded ? new MeshChannelKey(name, expanded) : null;
    }

    /// <summary>AES-CTR (encrypt == decrypt). Nonce = packet id (u64 LE) | from (u32 LE) | 0.</summary>
    public byte[] Transform(byte[] input, uint from, uint packetId)
    {
        var nonce = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(0, 8), packetId);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8, 4), from);
        var cipher = new Org.BouncyCastle.Crypto.BufferedBlockCipher(new SicBlockCipher(new AesEngine()));
        cipher.Init(true, new ParametersWithIV(new KeyParameter(Key), nonce));
        var output = new byte[input.Length];
        var written = cipher.ProcessBytes(input, 0, input.Length, output, 0);
        cipher.DoFinal(output, written);
        return output;
    }
}
