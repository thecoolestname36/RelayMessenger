using System.Buffers.Binary;
using System.Security.Cryptography;
using Meshtastic.Crypto;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace RelayMessenger.Client.Services.Mesh;

/// <summary>
/// Meshtastic-compatible cryptography implemented with managed code (BouncyCastle via the
/// Meshtastic NuGet), so it runs inside the Blazor WASM sandbox.
/// <list type="bullet">
/// <item>Channel packets: AES-CTR (128/256) with the expanded channel PSK; nonce = packetId (u64 LE) | fromNode (u32 LE) | 0u32.</item>
/// <item>Direct messages (PKI): X25519 + SHA256 → AES-CCM (8-byte tag) via <see cref="PKIEncryption"/>.</item>
/// </list>
/// </summary>
public static class MeshCrypto
{
    /// <summary>Meshtastic firmware default channel key (index 1 / "AQ==").</summary>
    public static readonly byte[] DefaultPsk =
        Convert.FromHexString("d4f1bb3a20290759f0bcffabcf4e6901");

    /// <summary>
    /// Expands a configured PSK into the AES key actually used on air.
    /// Empty or a single 0x00 byte means "no encryption" (returns an empty array).
    /// A single byte N (1..255) selects the default key with its last byte bumped by N-1.
    /// 16 or 32 bytes are used as-is.
    /// </summary>
    public static byte[] ExpandPsk(ReadOnlySpan<byte> psk)
    {
        if (psk.Length == 0 || (psk.Length == 1 && psk[0] == 0))
            return [];

        if (psk.Length == 1)
        {
            var key = (byte[])DefaultPsk.Clone();
            key[^1] = (byte)(key[^1] + psk[0] - 1);
            return key;
        }

        if (psk.Length == 16 || psk.Length == 32)
            return psk.ToArray();

        // Firmware pads short keys with zeros up to the next valid AES size.
        var padded = new byte[psk.Length < 16 ? 16 : 32];
        psk[..Math.Min(psk.Length, padded.Length)].CopyTo(padded);
        return padded;
    }

    /// <summary>Expands a base64 PSK as typed by users / shown in the Meshtastic apps.</summary>
    public static byte[] ExpandPsk(string base64Psk)
        => ExpandPsk(string.IsNullOrWhiteSpace(base64Psk) ? [] : Convert.FromBase64String(base64Psk.Trim()));

    /// <summary>Channel hash carried in <c>MeshPacket.Channel</c>: XOR(name bytes) ^ XOR(expanded key bytes).</summary>
    public static byte ChannelHash(string channelName, ReadOnlySpan<byte> expandedKey)
    {
        ArgumentNullException.ThrowIfNull(channelName);
        byte h = 0;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(channelName)) h ^= b;
        foreach (var b in expandedKey) h ^= b;
        return h;
    }

    /// <summary>Builds the 16-byte channel AES-CTR nonce.</summary>
    public static byte[] ChannelNonce(uint fromNode, uint packetId)
    {
        var nonce = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(0, 8), packetId);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8, 4), fromNode);
        return nonce;
    }

    /// <summary>One cached CTR cipher with the AES key schedule of <see cref="Key"/> already expanded.</summary>
    private sealed class CachedCtr(byte[] key)
    {
        public readonly byte[] Key = key;
        public readonly BufferedBlockCipher Cipher = new(new SicBlockCipher(new AesEngine()));
        public bool Keyed;
    }

    private const int CtrCacheSize = 4;

    // Per thread, so a cipher instance is never shared between threads. Tiny: a handful of channel keys.
    [ThreadStatic] private static CachedCtr?[]? t_ctrCache;
    [ThreadStatic] private static int t_ctrNext;

    private static CachedCtr GetCtr(ReadOnlySpan<byte> key)
    {
        var cache = t_ctrCache ??= new CachedCtr?[CtrCacheSize];
        foreach (var entry in cache)
            if (entry != null && key.SequenceEqual(entry.Key)) return entry;

        var created = new CachedCtr(key.ToArray());
        cache[t_ctrNext] = created;
        t_ctrNext = (t_ctrNext + 1) % CtrCacheSize;
        return created;
    }

    /// <summary>
    /// AES-CTR transform (encrypt == decrypt). Thread-safe: each thread keeps its own small cache of
    /// CTR ciphers keyed by the expanded channel key (compared by content), so the AES key schedule is
    /// computed once per key and only the nonce is re-initialised per packet. (Meshtastic's
    /// <c>PacketEncryption.TransformPacket</c> shares one static cipher and is not thread-safe.)
    /// </summary>
    public static byte[] TransformChannel(ReadOnlySpan<byte> input, ReadOnlySpan<byte> expandedKey, uint fromNode, uint packetId)
    {
        if (expandedKey.Length is not (16 or 32))
            throw new ArgumentException("Channel key must be 16 or 32 bytes (expanded).", nameof(expandedKey));

        var ctr = GetCtr(expandedKey);
        var nonce = ChannelNonce(fromNode, packetId);
        // First use: key + IV. Later packets: IV only (null key parameters keep the expanded key schedule).
        ctr.Cipher.Init(true, new ParametersWithIV(ctr.Keyed ? null : new KeyParameter(ctr.Key), nonce));
        ctr.Keyed = true;

        var output = new byte[input.Length];
        var written = ctr.Cipher.ProcessBytes(input, output);
        ctr.Cipher.DoFinal(output.AsSpan(written));
        return output;
    }

    /// <summary>Generates an X25519 key pair (32-byte private, 32-byte public).</summary>
    public static (byte[] PrivateKey, byte[] PublicKey) GenerateKeyPair()
    {
        var priv = PKIEncryption.GeneratePrivateKey();
        return (priv, PKIEncryption.GetPublicKeyFromPrivateKey(priv));
    }

    /// <summary>The X25519 public key for a 32-byte private key.</summary>
    public static byte[] PublicKeyFromPrivate(byte[] privateKey) => PKIEncryption.GetPublicKeyFromPrivateKey(privateKey);

    /// <summary>PKI-encrypts a serialized <c>Data</c> for <paramref name="recipientPublicKey"/>. Output = ciphertext | tag(8) | extraNonce(4).</summary>
    public static byte[] EncryptPki(byte[] senderPrivateKey, byte[] recipientPublicKey, byte[] plaintext, uint packetId, uint senderNode)
        => PKIEncryption.Encrypt(senderPrivateKey, recipientPublicKey, plaintext, packetId, senderNode);

    /// <summary>PKI-decrypts a DM addressed to us. Returns null when authentication fails.</summary>
    public static byte[]? DecryptPki(byte[] recipientPrivateKey, byte[] senderPublicKey, byte[] encrypted, uint packetId, uint senderNode)
    {
        try
        {
            return PKIEncryption.Decrypt(recipientPrivateKey, senderPublicKey, encrypted, packetId, senderNode);
        }
        // InvalidOperationException: the sender's key is no usable one (a low-order point), so there is no shared secret.
        catch (Exception ex) when (ex is Org.BouncyCastle.Crypto.InvalidCipherTextException or ArgumentException or CryptographicException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Random non-zero 32-bit packet id.</summary>
    public static uint NewPacketId()
    {
        Span<byte> b = stackalloc byte[4];
        uint id;
        do
        {
            RandomNumberGenerator.Fill(b);
            id = BinaryPrimitives.ReadUInt32LittleEndian(b);
        } while (id == 0);
        return id;
    }
}
