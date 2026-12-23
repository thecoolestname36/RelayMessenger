using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc8032;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.Mesh;

/// <summary>
/// The keys a channel has on <c>web/</c>, made from its name and PSK (docs/conversation-modes-plan.md §5.2), and what the web app
/// signs with them. Every member's app makes the same ones; nothing of them is sent but the public half, the <b>channel id</b>, and
/// signatures (<see cref="DirectChannel"/> has the labels and the checks). It uses only BouncyCastle and <c>Shared</c>, so a server
/// <b>test</b> project can link this file; no server assembly refers to it.
/// <list type="bullet">
/// <item>Secret: <c>HKDF-SHA256(expanded PSK, "relaymessenger/channel-secret/v1" ‖ UTF-8 name)</c>, no salt, 32 bytes. So two names on
/// one PSK are two channels. A default key counts as its 16 known bytes, no key as none (an empty input).</item>
/// <item>Signing key: Ed25519 from <c>HKDF-SHA256(secret, "relaymessenger/direct-channel-sign/v1")</c>.</item>
/// <item>Sealing key: AES-256 from <c>HKDF-SHA256(secret, "relaymessenger/direct-channel-seal/v1")</c>
/// (<see cref="WebMessage.SealForChannel(ReadOnlySpan{byte}, WebTopic, uint, ReadOnlySpan{byte})"/>).</item>
/// </list>
/// </summary>
public static class DirectChannelKeys
{
    /// <summary>The channel's keys from its name and expanded PSK (16 or 32 bytes, or empty for a channel with no key).</summary>
    public static DirectChannelKey Derive(string name, ReadOnlySpan<byte> expandedPsk)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var secret = Hkdf(expandedPsk.ToArray(), DirectChannel.SecretLabel + name);
        return new DirectChannelKey(secret, Hkdf(secret, DirectChannel.SignLabel), Hkdf(secret, DirectChannel.SealLabel));
    }

    /// <summary>The member certificate (64 bytes) of <paramref name="memberKey"/>, the identity public key it names.</summary>
    public static byte[] SignMember(DirectChannelKey key, ReadOnlySpan<byte> memberKey)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Sign(key, DirectChannel.MemberMessage(memberKey));
    }

    /// <summary>The text signature (64 bytes) for the <c>app-sig</c> header of a Broadcast text on the channel.</summary>
    public static byte[] SignText(DirectChannelKey key, ReadOnlySpan<byte> senderKey, uint packetId, string channelName)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Sign(key, ChannelSignature.TextMessage(senderKey, packetId, channelName));
    }

    private static byte[] Hkdf(byte[] input, string info)
    {
        var hkdf = new HkdfBytesGenerator(new Sha256Digest());
        hkdf.Init(new HkdfParameters(input, null, Encoding.UTF8.GetBytes(info)));
        var output = new byte[WebMessage.KeyLength];
        hkdf.GenerateBytes(output, 0, output.Length);
        return output;
    }

    private static byte[] Sign(DirectChannelKey key, byte[] message)
    {
        var signature = new byte[Ed25519.SignatureSize];
        Ed25519.Sign(key.PrivateKey, 0, key.PublicKey, 0, message, 0, message.Length, signature, 0);
        return signature;
    }
}

/// <summary>A channel's keys on <c>web/</c> (<see cref="DirectChannelKeys.Derive"/>). Only <see cref="ChannelId"/> may leave the web app.</summary>
public sealed class DirectChannelKey
{
    internal DirectChannelKey(byte[] secret, byte[] privateKey, byte[] sealingKey)
    {
        Secret = secret;
        PrivateKey = privateKey;
        SealingKey = sealingKey;
        PublicKey = new byte[Ed25519.PublicKeySize];
        Ed25519.GeneratePublicKey(privateKey, 0, PublicKey, 0);
        ChannelId = ChannelKeyId.FromPublicKey(PublicKey);
    }

    /// <summary>What the other keys are made from. Internal, as the two below: the web app seals and signs with them, and tests search what is sent for them.</summary>
    internal byte[] Secret { get; }

    /// <summary>The signing key's 32-byte seed.</summary>
    internal byte[] PrivateKey { get; }

    /// <summary>The AES-256 key that seals and opens everything in the channel.</summary>
    internal byte[] SealingKey { get; }

    /// <summary>The public signing key, 32 bytes.</summary>
    public byte[] PublicKey { get; }

    /// <summary>The public signing key as 64 lower-case hex: how the relay, Relay Services and every topic name the channel.</summary>
    public string ChannelId { get; }
}
