using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc8032;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.Mesh;

/// <summary>
/// A channel's signing key and what the web app signs with it (docs/no-server-keys-plan.md §2.3). The only code that turns a
/// PSK into a signing key: the web app's. It uses only BouncyCastle and <c>Shared</c>, so a server <b>test</b> project can
/// link this file to make signed packets and certificates; no server assembly refers to it.
/// <list type="bullet">
/// <item>Seed: <c>HKDF-SHA256(ikm = expanded PSK, salt = none, info = "relaymessenger/channel-sign/v1")</c>, 32 bytes.</item>
/// <item>Key pair: Ed25519 from that seed. A keyless channel (an empty expanded PSK) has none.</item>
/// <item>Signatures: <see cref="ChannelSignature.TextMessage"/> and <see cref="ChannelSignature.MemberMessage"/>.</item>
/// </list>
/// </summary>
public static class ChannelSigner
{
    /// <summary>HKDF info: keeps the signing key apart from any other use of the PSK.</summary>
    public const string Info = "relaymessenger/channel-sign/v1";

    /// <summary>The channel's key pair from its expanded PSK (16 or 32 bytes); null for an empty PSK (a keyless channel).</summary>
    public static ChannelSigningKey? Derive(ReadOnlySpan<byte> expandedPsk)
    {
        if (expandedPsk.IsEmpty) return null;
        var hkdf = new HkdfBytesGenerator(new Sha256Digest());
        hkdf.Init(new HkdfParameters(expandedPsk.ToArray(), null, Encoding.UTF8.GetBytes(Info)));
        var seed = new byte[Ed25519.SecretKeySize];
        hkdf.GenerateBytes(seed, 0, seed.Length);
        var publicKey = new byte[Ed25519.PublicKeySize];
        Ed25519.GeneratePublicKey(seed, 0, publicKey, 0);
        return new ChannelSigningKey(seed, publicKey);
    }

    /// <summary>The text signature (64 bytes) for the <c>app-sig</c> header of a channel text.</summary>
    public static byte[] SignText(ChannelSigningKey key, ReadOnlySpan<byte> senderKey, uint packetId, string channelName)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Sign(key, ChannelSignature.TextMessage(senderKey, packetId, channelName));
    }

    /// <summary>The member certificate (64 bytes) of <paramref name="memberKey"/>, the identity public key it names.</summary>
    public static byte[] SignMember(ChannelSigningKey key, ReadOnlySpan<byte> memberKey, string channelName)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Sign(key, ChannelSignature.MemberMessage(memberKey, channelName));
    }

    /// <summary>
    /// The channel's conversation id: hash <c>xor(UTF-8 name) ^ xor(expanded PSK)</c>, as the firmware's, and the key id of its
    /// public signing key, or <see cref="ChannelKeyId.Keyless"/> for an empty PSK. Throws for an invalid name.
    /// </summary>
    public static KeyedConversationId ConversationId(string name, ReadOnlySpan<byte> expandedPsk)
    {
        ArgumentNullException.ThrowIfNull(name);
        byte hash = 0;
        foreach (var b in Encoding.UTF8.GetBytes(name)) hash ^= b;
        foreach (var b in expandedPsk) hash ^= b;
        var key = Derive(expandedPsk);
        return KeyedConversationId.Channel(name, hash, key is null ? ChannelKeyId.Keyless : key.KeyId);
    }

    private static byte[] Sign(ChannelSigningKey key, byte[] message)
    {
        var signature = new byte[Ed25519.SignatureSize];
        Ed25519.Sign(key.PrivateKey, 0, key.PublicKey, 0, message, 0, message.Length, signature, 0);
        return signature;
    }
}

/// <summary>A channel's Ed25519 key pair (<see cref="ChannelSigner.Derive"/>). The private half never leaves the web app.</summary>
public sealed class ChannelSigningKey
{
    internal ChannelSigningKey(byte[] privateKey, byte[] publicKey)
    {
        PrivateKey = privateKey;
        PublicKey = publicKey;
        KeyId = ChannelKeyId.FromPublicKey(publicKey);
    }

    /// <summary>The 32-byte seed. Internal: only the signer and tests that search what is sent for it read it.</summary>
    internal byte[] PrivateKey { get; }

    /// <summary>The public half, 32 bytes: may go to a server and onto the wire.</summary>
    public byte[] PublicKey { get; }

    /// <summary>The public half as a key id (<see cref="ChannelKeyId"/>).</summary>
    public string KeyId { get; }
}
