using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc7748;

// The pinned test vector fixes the nonce, which the public Seal never lets a caller choose.
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("RelayMessenger.Shared.UnitTests")]

namespace RelayMessenger.Shared.Services;

/// <summary>
/// The content of a <see cref="WebTopic.Text"/> message. <paramref name="Invite"/>: the token of a contact link.
/// <paramref name="ReplyId"/>: the conversation's message it answers, as Meshtastic's <c>Data.reply_id</c> (docs/reactions-plan.md);
/// 0 for none, and then left out, so a plain text is what it always was. <paramref name="Position"/>: a shared location
/// (docs/location-share-plan.md); null for none, and then left out.
/// </summary>
public sealed record WebText(string Text, long SentMs, string Name, string? Invite = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] uint ReplyId = 0,
    WebPosition? Position = null);

/// <summary>
/// A location inside a <see cref="WebText"/>. <paramref name="LatitudeI"/> and <paramref name="LongitudeI"/>: degrees times
/// 1e-7 as Meshtastic's <c>Position</c>, already rounded by the sender to <paramref name="PrecisionBits"/> (1 to 32, the
/// channel precision as in the firmware). <paramref name="Time"/>: when the position was taken, Unix seconds.
/// </summary>
public sealed record WebPosition(int LatitudeI, int LongitudeI, int PrecisionBits, long Time);

/// <summary>The content of a <see cref="WebTopic.Mode"/> message: "this conversation is Direct", with the ids of ignored texts.</summary>
public sealed record WebMode(uint[] Ignored);

/// <summary>The content of a <see cref="WebTopic.Ack"/> message: the ids of the other person's texts that this device has.</summary>
public sealed record WebAck(uint[] Ids);

/// <summary>
/// The content of a <see cref="WebTopic.React"/> message: <paramref name="Emoji"/> on the conversation's message
/// <paramref name="ReplyId"/>, as Meshtastic's <c>Data.emoji</c> and <c>Data.reply_id</c>.
/// </summary>
public sealed record WebReaction(uint ReplyId, string Emoji, long SentMs);

/// <summary>
/// The sealed payload of a Direct message (docs/direct-delivery-plan.md, Message format):
/// <c>version (1) ‖ id (u32 LE) ‖ nonce (13) ‖ ciphertext ‖ tag (16)</c>. X25519 between the two identity keys, HKDF-SHA256
/// (label <see cref="Info"/>, no salt), AES-256-CCM with the topic ‖ version ‖ id as associated data, so a message cannot be
/// moved to another conversation, turned around or given another id. Both parties derive the same key, so the sender's other
/// devices open what the sender sealed. Opening proves that one of the two made it, not which one; the topic's <c>from</c> is
/// what the relay checked. The id stays in the clear: History and Push recognise a repeat by it. BouncyCastle only, as
/// <see cref="ChannelSignature"/>.
/// </summary>
public static class WebMessage
{
    public const byte Version = 1;
    public const string Info = "relaymessenger/web-dm/v1";

    public const int KeyLength = 32;
    public const int NonceLength = 13;
    public const int TagLength = 16;
    private const int HeaderLength = 1 + sizeof(uint) + NonceLength;

    /// <summary>The largest payload the relay accepts. A 2,000-byte text fits however JSON escapes it (six bytes for one at worst).</summary>
    public const int MaxPayloadLength = 16_384;
    public const int MaxTextBytes = 2_000;
    public const int MaxIgnoredIds = 50;

    /// <summary>The most ids one <c>ack</c> carries.</summary>
    public const int MaxAckIds = 50;

    /// <summary>The longest reaction, in UTF-8 bytes: one emoji, however many code points it joins (a family, a flag, a skin tone).</summary>
    public const int MaxReactionBytes = 64;

    /// <summary>
    /// Seals <paramref name="content"/> (the JSON of a <see cref="WebText"/> or <see cref="WebMode"/>) between the two keys of
    /// <paramref name="topic"/>; either party can. Throws for a private key that is neither party of the topic, a low-order
    /// key in it, and a result over <see cref="MaxPayloadLength"/>.
    /// </summary>
    public static byte[] Seal(ReadOnlySpan<byte> ownPrivateKey, WebTopic topic, uint id, ReadOnlySpan<byte> content)
    {
        Span<byte> nonce = stackalloc byte[NonceLength];
        RandomNumberGenerator.Fill(nonce);
        return Seal(ownPrivateKey, topic, id, content, nonce);
    }

    internal static byte[] Seal(ReadOnlySpan<byte> ownPrivateKey, WebTopic topic, uint id, ReadOnlySpan<byte> content, ReadOnlySpan<byte> nonce)
    {
        ArgumentNullException.ThrowIfNull(topic);
        if (ownPrivateKey.Length != KeyLength) throw new ArgumentException("A private key is 32 bytes.", nameof(ownPrivateKey));
        if (HeaderLength + content.Length + TagLength > MaxPayloadLength) throw new ArgumentException("The message is too long.", nameof(content));
        var key = DeriveKey(ownPrivateKey, topic) ?? throw new ArgumentException("The key is not a party of this topic, or the other key is not usable.", nameof(ownPrivateKey));

        var payload = new byte[HeaderLength + content.Length + TagLength];
        payload[0] = Version;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(1), id);
        nonce.CopyTo(payload.AsSpan(1 + sizeof(uint)));
        var ccm = Cipher(true, key, nonce, topic, id);
        var input = content.ToArray();
        var written = ccm.ProcessBytes(input, 0, input.Length, payload, HeaderLength);
        ccm.DoFinal(payload, HeaderLength + written);
        return payload;
    }

    /// <summary>
    /// Opens a payload sealed between the keys of <paramref name="topic"/>, with the private key of either. Null for anything
    /// that does not open (another topic, id, version, key or byte); never throws for bad input.
    /// </summary>
    public static byte[]? Open(ReadOnlySpan<byte> ownPrivateKey, WebTopic topic, ReadOnlySpan<byte> payload)
    {
        if (topic is null || ownPrivateKey.Length != KeyLength || !TryReadId(payload, out var id)) return null;
        var key = DeriveKey(ownPrivateKey, topic);
        if (key is null) return null;
        try
        {
            var ccm = Cipher(false, key, payload.Slice(1 + sizeof(uint), NonceLength), topic, id);
            var input = payload[HeaderLength..].ToArray();
            var output = new byte[ccm.GetOutputSize(input.Length)];
            var written = ccm.ProcessBytes(input, 0, input.Length, output, 0);
            written += ccm.DoFinal(output, written);
            return output.AsSpan(0, written).ToArray();
        }
        catch (Org.BouncyCastle.Crypto.InvalidCipherTextException) { return null; }
    }

    /// <summary>
    /// The id of a payload, without a key (History and Push need only this). False for an unknown version, and for a length
    /// that cannot be a message or is over <see cref="MaxPayloadLength"/>.
    /// </summary>
    public static bool TryReadId(ReadOnlySpan<byte> payload, out uint id)
    {
        id = 0;
        if (payload.Length < HeaderLength + TagLength || payload.Length > MaxPayloadLength || payload[0] != Version) return false;
        id = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(1, sizeof(uint)));
        return true;
    }

    /// <summary>The content of a <see cref="WebTopic.Text"/> message; null for bad JSON, an empty text or one over <see cref="MaxTextBytes"/>, no name, or a position out of range.</summary>
    public static WebText? ReadText(ReadOnlySpan<byte> content)
    {
        var text = ServicesJson.Deserialize<WebText>(content);
        return text is { Text: { Length: > 0 } t, Name: not null } && Encoding.UTF8.GetByteCount(t) <= MaxTextBytes
            && (text.Position is not { } p || PositionInRange(p)) ? text : null;
    }

    /// <summary>Latitude and longitude within the globe, precision 1 to 32, a time. (0, 0) passes: the client drops it.</summary>
    private static bool PositionInRange(WebPosition p)
        => Math.Abs((long)p.LatitudeI) <= 900_000_000 && Math.Abs((long)p.LongitudeI) <= 1_800_000_000
        && p.PrecisionBits is >= 1 and <= 32 && p.Time > 0;

    /// <summary>The content of a <see cref="WebTopic.Mode"/> message; null for bad JSON or more than <see cref="MaxIgnoredIds"/> ids.</summary>
    public static WebMode? ReadMode(ReadOnlySpan<byte> content)
    {
        var mode = ServicesJson.Deserialize<WebMode>(content);
        return mode is { Ignored.Length: <= MaxIgnoredIds } ? mode : null;
    }

    /// <summary>The content of a <see cref="WebTopic.Ack"/> message; null for bad JSON, no id or more than <see cref="MaxAckIds"/>.</summary>
    public static WebAck? ReadAck(ReadOnlySpan<byte> content)
    {
        var ack = ServicesJson.Deserialize<WebAck>(content);
        return ack is { Ids.Length: > 0 and <= MaxAckIds } ? ack : null;
    }

    /// <summary>The content of a <see cref="WebTopic.React"/> message; null for bad JSON, no message named, or an empty or over-long emoji.</summary>
    public static WebReaction? ReadReaction(ReadOnlySpan<byte> content)
    {
        var reaction = ServicesJson.Deserialize<WebReaction>(content);
        return reaction is { ReplyId: not 0, Emoji: { Length: > 0 } e } && Encoding.UTF8.GetByteCount(e) <= MaxReactionBytes ? reaction : null;
    }

    /// <summary>The key of the topic's two parties, from our private key; null if we are neither or the other key is low-order.</summary>
    private static byte[]? DeriveKey(ReadOnlySpan<byte> ownPrivateKey, WebTopic topic)
    {
        var ownPublic = new byte[KeyLength];
        X25519.ScalarMultBase(ownPrivateKey.ToArray(), 0, ownPublic, 0);
        var toKey = topic.ToKey;
        var fromKey = topic.FromKey;
        var other = ownPublic.AsSpan().SequenceEqual(toKey) ? fromKey
            : ownPublic.AsSpan().SequenceEqual(fromKey) ? toKey
            : null;
        if (other is null) return null;

        var secret = new byte[KeyLength];
        // False for a low-order public key (an all-zero secret would seal to a known key).
        if (!X25519.CalculateAgreement(ownPrivateKey.ToArray(), 0, other, 0, secret, 0)) return null;
        var hkdf = new HkdfBytesGenerator(new Sha256Digest());
        hkdf.Init(new HkdfParameters(secret, null, Encoding.UTF8.GetBytes(Info)));
        var key = new byte[KeyLength];
        hkdf.GenerateBytes(key, 0, key.Length);
        return key;
    }

    private static CcmBlockCipher Cipher(bool encrypt, byte[] key, ReadOnlySpan<byte> nonce, WebTopic topic, uint id)
    {
        var topicBytes = Encoding.UTF8.GetBytes(topic.Topic);
        var associated = new byte[topicBytes.Length + 1 + sizeof(uint)];
        topicBytes.CopyTo(associated, 0);
        associated[topicBytes.Length] = Version;
        BinaryPrimitives.WriteUInt32LittleEndian(associated.AsSpan(topicBytes.Length + 1), id);
        var ccm = new CcmBlockCipher(new AesEngine());
        ccm.Init(encrypt, new AeadParameters(new KeyParameter(key), TagLength * 8, nonce.ToArray(), associated));
        return ccm;
    }
}
