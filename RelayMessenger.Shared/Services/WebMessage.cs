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
/// The content of a <see cref="WebTopic.Text"/>, between two people or in a channel. <paramref name="Name"/> and
/// <paramref name="ShortName"/>: the sender's names, because nothing announces them on the mesh. <paramref name="Invite"/>: the token
/// of a contact link (messages only). <paramref name="ReplyId"/>: the conversation's message it answers, as Meshtastic's
/// <c>Data.reply_id</c> (docs/reactions-plan.md); 0 for none, and then left out. <paramref name="Position"/>: a location shared in a
/// message (docs/location-share-plan.md); null for none, and then left out.
/// </summary>
public sealed record WebText(string Text, long SentMs, string Name, string ShortName, string? Invite = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] uint ReplyId = 0,
    WebPosition? Position = null);

/// <summary>
/// A place as Meshtastic's <c>Position</c> has it. <paramref name="LatitudeI"/> and <paramref name="LongitudeI"/>: degrees times
/// 1e-7, already rounded by the sender to <paramref name="PrecisionBits"/> (1 to 32, the channel precision as in the firmware).
/// <paramref name="Time"/>: when the position was taken, Unix seconds.
/// </summary>
public sealed record WebPosition(int LatitudeI, int LongitudeI, int PrecisionBits, long Time);

/// <summary>The content of a <see cref="WebTopic.Position"/>: a member's position in a Direct channel, with the member's names.</summary>
public sealed record WebLocation(WebPosition Position, string Name, string ShortName);

/// <summary>
/// The content of a <see cref="WebTopic.Pin"/>: Meshtastic's <c>Waypoint</c>, field by field. <paramref name="PinId"/>: its id, one
/// everywhere, whichever places it was sent to. <paramref name="Expire"/>: Unix seconds; <c>int.MaxValue</c> never, 1 deletes it.
/// <paramref name="LockedTo"/>: the node number that alone may change it, 0 for anybody. <paramref name="Icon"/>: a code point, 0 for
/// none. With the sender's names.
/// </summary>
public sealed record WebPin(uint PinId, int LatitudeI, int LongitudeI, uint Expire, uint LockedTo, string Title, string Message, uint Icon,
    long SentMs, string Name, string ShortName);

/// <summary>The content of a <see cref="WebTopic.Ack"/> message: the ids of the other person's texts that this device has.</summary>
public sealed record WebAck(uint[] Ids);

/// <summary>
/// The content of a <see cref="WebTopic.React"/>: <paramref name="Emoji"/> on the conversation's message
/// <paramref name="ReplyId"/>, as Meshtastic's <c>Data.emoji</c> and <c>Data.reply_id</c>, with the sender's names: in a channel it may
/// be the first thing somebody hears of them.
/// </summary>
public sealed record WebReaction(uint ReplyId, string Emoji, long SentMs, string Name, string ShortName);

/// <summary>The content of a <see cref="WebTopic.Share"/>: the sender's names. What makes the link valid is not in it: a member is not to know it from the thread.</summary>
public sealed record WebShare(long SentMs, string Name, string ShortName);

/// <summary>
/// The sealed payload of everything on <c>web/</c> (docs/direct-delivery-plan.md, Message format; docs/conversation-modes-plan.md §5.3):
/// <c>version (1) ‖ id (u32 LE) ‖ nonce (13) ‖ ciphertext ‖ tag (16)</c>. AES-256-CCM with the topic ‖ version ‖ id as associated
/// data, so nothing can be moved to another conversation, turned around or given another id. Only the key differs by scope:
/// <list type="bullet">
/// <item>a message (<see cref="Seal(ReadOnlySpan{byte}, WebTopic, uint, ReadOnlySpan{byte})"/>, <see cref="Open"/>): X25519 between the
/// two identity keys, HKDF-SHA256 (label <see cref="Info"/>, no salt). Both derive the same key, so the sender's other devices open
/// what the sender sealed;</item>
/// <item>a Direct channel (<see cref="SealForChannel(ReadOnlySpan{byte}, WebTopic, uint, ReadOnlySpan{byte})"/>,
/// <see cref="OpenForChannel"/>): the channel's sealing key (<see cref="DirectChannel"/>), which every member has.</item>
/// </list>
/// Opening proves that somebody who has the key made it, not who; the topic's <c>from</c> is what the relay checked. The id stays in
/// the clear: History and Push recognise a repeat by it. The content is JSON, but for <see cref="WebTopic.NodeInfo"/>, whose content
/// is Meshtastic's <c>User</c> message as bytes, and nothing at all when it asks for one. BouncyCastle only, as <see cref="ChannelSignature"/>.
/// </summary>
public static class WebMessage
{
    public const byte Version = 1;
    public const string Info = "relaymessenger/web-dm/v1";

    public const int KeyLength = 32;
    public const int NonceLength = 13;
    public const int TagLength = 16;
    private const int HeaderLength = 1 + sizeof(uint) + NonceLength;

    /// <summary>The largest payload the relay accepts, as on <c>msh/</c>. A whole text with names fits however JSON escapes it (six bytes for one at worst).</summary>
    public const int MaxPayloadLength = MeshTopic.MaxPayloadLength;

    /// <summary>Meshtastic's text limit, whichever way a text goes, so every text fits a radio.</summary>
    public const int MaxTextBytes = 200;

    /// <summary>Meshtastic's longest names, UTF-8 bytes (<c>User.long_name</c>, <c>User.short_name</c>).</summary>
    public const int MaxNameBytes = 39;
    public const int MaxShortNameBytes = 4;

    /// <summary>Meshtastic's longest waypoint name and description, UTF-8 bytes.</summary>
    public const int MaxPinTitleBytes = 29;
    public const int MaxPinMessageBytes = 99;


    /// <summary>The most ids one <c>ack</c> carries.</summary>
    public const int MaxAckIds = 50;

    /// <summary>The longest reaction, in UTF-8 bytes: one emoji, however many code points it joins (a family, a flag, a skin tone).</summary>
    public const int MaxReactionBytes = 64;

    /// <summary>
    /// Seals <paramref name="content"/> between the two keys of <paramref name="topic"/>, a message's; either party can. Throws for a
    /// channel's topic, a private key that is neither party of the topic, a low-order key in it, and a result over
    /// <see cref="MaxPayloadLength"/>.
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
        var key = DeriveKey(ownPrivateKey, topic) ?? throw new ArgumentException("The key is not a party of this topic, or the other key is not usable.", nameof(ownPrivateKey));
        return SealWith(key, topic, id, content, nonce);
    }

    /// <summary>
    /// Seals <paramref name="content"/> for the members of <paramref name="topic"/>'s Direct channel, with the channel's
    /// <paramref name="sealingKey"/> (32 bytes). Throws for a message's topic and a result over <see cref="MaxPayloadLength"/>.
    /// </summary>
    public static byte[] SealForChannel(ReadOnlySpan<byte> sealingKey, WebTopic topic, uint id, ReadOnlySpan<byte> content)
    {
        Span<byte> nonce = stackalloc byte[NonceLength];
        RandomNumberGenerator.Fill(nonce);
        return SealForChannel(sealingKey, topic, id, content, nonce);
    }

    internal static byte[] SealForChannel(ReadOnlySpan<byte> sealingKey, WebTopic topic, uint id, ReadOnlySpan<byte> content, ReadOnlySpan<byte> nonce)
    {
        ArgumentNullException.ThrowIfNull(topic);
        if (topic.IsMessage) throw new ArgumentException("A message is sealed between two people.", nameof(topic));
        if (sealingKey.Length != KeyLength) throw new ArgumentException("A sealing key is 32 bytes.", nameof(sealingKey));
        return SealWith(sealingKey.ToArray(), topic, id, content, nonce);
    }

    private static byte[] SealWith(byte[] key, WebTopic topic, uint id, ReadOnlySpan<byte> content, ReadOnlySpan<byte> nonce)
    {
        if (HeaderLength + content.Length + TagLength > MaxPayloadLength) throw new ArgumentException("The message is too long.", nameof(content));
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
        if (topic is null || ownPrivateKey.Length != KeyLength) return null;
        return DeriveKey(ownPrivateKey, topic) is { } key ? OpenWith(key, topic, payload) : null;
    }

    /// <summary>Opens a payload sealed for <paramref name="topic"/>'s Direct channel. Null for anything that does not open, a message's topic included; never throws for bad input.</summary>
    public static byte[]? OpenForChannel(ReadOnlySpan<byte> sealingKey, WebTopic topic, ReadOnlySpan<byte> payload)
        => topic is null || topic.IsMessage || sealingKey.Length != KeyLength ? null : OpenWith(sealingKey.ToArray(), topic, payload);

    private static byte[]? OpenWith(byte[] key, WebTopic topic, ReadOnlySpan<byte> payload)
    {
        if (!TryReadId(payload, out var id)) return null;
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

    /// <summary>The content of a <see cref="WebTopic.Text"/>; null for bad JSON, an empty text or one over <see cref="MaxTextBytes"/>, a name missing or too long, or a position out of range.</summary>
    public static WebText? ReadText(ReadOnlySpan<byte> content)
    {
        var text = ServicesJson.Deserialize<WebText>(content);
        return text is { Text.Length: > 0 } && Fits(text.Text, MaxTextBytes) && AreNames(text.Name, text.ShortName)
            && (text.Position is not { } p || PositionInRange(p)) ? text : null;
    }

    /// <summary>The content of a <see cref="WebTopic.Position"/>; null for bad JSON, a name missing or too long, or a position out of range.</summary>
    public static WebLocation? ReadLocation(ReadOnlySpan<byte> content)
    {
        var location = ServicesJson.Deserialize<WebLocation>(content);
        return location is { Position: { } p } && PositionInRange(p) && AreNames(location.Name, location.ShortName) ? location : null;
    }

    /// <summary>The content of a <see cref="WebTopic.Pin"/>; null for bad JSON, no id, a place off the globe, no expiry, or a title, message or name missing or too long.</summary>
    public static WebPin? ReadPin(ReadOnlySpan<byte> content)
    {
        var pin = ServicesJson.Deserialize<WebPin>(content);
        return pin is { PinId: not 0, Expire: not 0 } && OnTheGlobe(pin.LatitudeI, pin.LongitudeI) && Fits(pin.Title, MaxPinTitleBytes)
            && Fits(pin.Message, MaxPinMessageBytes) && AreNames(pin.Name, pin.ShortName) ? pin : null;
    }

    /// <summary>On the globe, precision 1 to 32, a time. (0, 0) passes: the client drops it.</summary>
    private static bool PositionInRange(WebPosition p) => OnTheGlobe(p.LatitudeI, p.LongitudeI) && p.PrecisionBits is >= 1 and <= 32 && p.Time > 0;

    private static bool OnTheGlobe(int latitudeI, int longitudeI)
        => Math.Abs((long)latitudeI) <= 900_000_000 && Math.Abs((long)longitudeI) <= 1_800_000_000;

    private static bool Fits(string? text, int maxBytes) => text is not null && Encoding.UTF8.GetByteCount(text) <= maxBytes;

    private static bool AreNames(string? name, string? shortName) => Fits(name, MaxNameBytes) && Fits(shortName, MaxShortNameBytes);

    /// <summary>The content of a <see cref="WebTopic.Ack"/> message; null for bad JSON, no id or more than <see cref="MaxAckIds"/>.</summary>
    public static WebAck? ReadAck(ReadOnlySpan<byte> content)
    {
        var ack = ServicesJson.Deserialize<WebAck>(content);
        return ack is { Ids.Length: > 0 and <= MaxAckIds } ? ack : null;
    }

    /// <summary>The content of a <see cref="WebTopic.React"/>; null for bad JSON, no message named, an empty or over-long emoji, or a name missing or too long.</summary>
    public static WebReaction? ReadReaction(ReadOnlySpan<byte> content)
    {
        var reaction = ServicesJson.Deserialize<WebReaction>(content);
        return reaction is { ReplyId: not 0, Emoji.Length: > 0 } && Fits(reaction.Emoji, MaxReactionBytes) && AreNames(reaction.Name, reaction.ShortName) ? reaction : null;
    }

    /// <summary>The content of a <see cref="WebTopic.Share"/>; null for bad JSON, or a name missing or too long.</summary>
    public static WebShare? ReadShare(ReadOnlySpan<byte> content)
    {
        var share = ServicesJson.Deserialize<WebShare>(content);
        return share is not null && AreNames(share.Name, share.ShortName) ? share : null;
    }

    /// <summary>The key of a message's two parties, from our private key; null for a channel's topic, if we are neither, or the other key is low-order.</summary>
    private static byte[]? DeriveKey(ReadOnlySpan<byte> ownPrivateKey, WebTopic topic)
    {
        if (!topic.IsMessage) return null;
        var ownPublic = new byte[KeyLength];
        X25519.ScalarMultBase(ownPrivateKey.ToArray(), 0, ownPublic, 0);
        var toKey = topic.AddressKey;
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
