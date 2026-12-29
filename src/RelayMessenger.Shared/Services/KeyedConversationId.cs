using System.Globalization;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// A conversation as Relay Services and the web app name it (approvals, statuses, hub groups, push; docs/no-server-keys-plan.md §2.1,
/// docs/conversation-modes-plan.md §6). A channel has two sides, each with an id of its own:
/// <list type="bullet">
/// <item>a channel's Direct side: its channel id (<see cref="DirectChannel"/>), text <c>dc:{channel id}</c>. It carries no name;</item>
/// <item>a channel's Broadcast side: its name, 1-byte hash and key id (<see cref="ChannelKeyId"/>: its public signing key, or
/// <see cref="ChannelKeyId.Keyless"/>), text <c>ch:{hash}:{keyId}:{name}</c>. A name may contain <c>:</c>, so it is parsed
/// with a four-part split and the name last;</item>
/// <item>a DM: the two identity public keys, text <c>dm:{keyLo}:{keyHi}</c> (64 lower-case hex each, the lower first by
/// ordinal comparison). A DM by node numbers does not parse.</item>
/// </list>
/// <para>Who is a member: <see cref="MembershipRule"/>. Where its packets are stored: <see cref="Bucket"/>.</para>
/// </summary>
public sealed record KeyedConversationId
{
    /// <summary>The longest text form: a DM (132); a channel's Broadcast side is at most 104, its Direct side 67.</summary>
    public const int MaxLength = ConversationId.MaxLength;

    private KeyedConversationId(ConversationId bucket, string? keyId)
    {
        Bucket = bucket;
        KeyId = keyId;
    }

    /// <summary>The storage bucket: a Broadcast side's <c>(name, hash)</c> (shared by every key of that name and hash), a Direct side's channel id, or the DM's key pair.</summary>
    public ConversationId Bucket { get; }

    /// <summary>The key id of a channel's Broadcast side; null otherwise.</summary>
    public string? KeyId { get; }

    /// <summary>A message conversation between two people; false for both sides of a channel.</summary>
    public bool IsMessage => Bucket.IsMessage;

    /// <summary>The channel id of a channel's Direct side; null otherwise.</summary>
    public string? ChannelId => Bucket.ChannelId;

    /// <summary>The name of a channel's Broadcast side; null otherwise (a Direct side's id tells no name).</summary>
    public string? ChannelName => Bucket.ChannelName;
    public byte ChannelHash => Bucket.ChannelHash;

    /// <summary>For a DM the lower public key (64 lower-case hex); null for a channel.</summary>
    public string? KeyLo => Bucket.KeyLo;

    /// <summary>For a DM the higher public key (64 lower-case hex); null for a channel.</summary>
    public string? KeyHi => Bucket.KeyHi;

    /// <summary>The Broadcast side of a channel with no key (<see cref="ChannelKeyId.Keyless"/>): public, so there is nothing to prove.</summary>
    public bool IsKeyless => KeyId == ChannelKeyId.Keyless;

    /// <summary>A channel's Direct side. Throws for anything but a channel id's text form.</summary>
    public static KeyedConversationId DirectChannel(string channelId) => new(ConversationId.DirectChannel(channelId), null);

    /// <summary>A channel's Broadcast side. Throws for an invalid name or key id text.</summary>
    public static KeyedConversationId Channel(string name, byte hash, string keyId)
    {
        if (!ChannelKeyId.IsValid(keyId)) throw new ArgumentException("Invalid key id.", nameof(keyId));
        return new KeyedConversationId(ConversationId.Channel(name, hash), keyId);
    }

    /// <summary>The DM of two identity public keys (order does not matter). Throws as <see cref="ConversationId.DirectKeys"/>.</summary>
    public static KeyedConversationId Direct(ReadOnlySpan<byte> keyA, ReadOnlySpan<byte> keyB)
        => new(ConversationId.DirectKeys(keyA, keyB), null);

    /// <summary>The public signing key in this side's id: false for a DM, a keyless Broadcast side or an id that is not a valid key.</summary>
    public bool TryGetChannelKey(out byte[] key) => ChannelKeyId.TryGetPublicKey(ChannelId ?? KeyId, out key);

    /// <summary>True when this is a DM and <paramref name="key"/> is one of its two public keys.</summary>
    public bool IncludesKey(ReadOnlySpan<byte> key) => Bucket.IncludesKey(key);

    /// <summary>The other party's public key when <paramref name="key"/> is one of this DM's two; null otherwise.</summary>
    public byte[]? PeerOf(ReadOnlySpan<byte> key)
    {
        if (!IncludesKey(key)) return null;
        var hex = Convert.ToHexStringLower(key);
        return Convert.FromHexString(hex == KeyLo ? KeyHi! : KeyLo!);
    }

    public override string ToString()
        => ChannelName is null
            ? Bucket.ToString()
            : $"ch:{ChannelHash.ToString(CultureInfo.InvariantCulture)}:{KeyId}:{ChannelName}";

    /// <summary>
    /// Parses the text form; false for anything malformed, including a DM by node numbers and an old 16-hex key id (never
    /// throws). A channel's key id is checked as text only: whether it is a valid key is <see cref="TryGetChannelKey"/>.
    /// </summary>
    public static bool TryParse(string? text, out KeyedConversationId id)
    {
        id = null!;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength) return false;
        if (text.StartsWith("dm:", StringComparison.Ordinal) || text.StartsWith("dc:", StringComparison.Ordinal))
        {
            if (!ConversationId.TryParse(text, out var bucket) || !(bucket.HasKeys || bucket.ChannelId is not null)) return false;
            id = new KeyedConversationId(bucket, null);
            return true;
        }
        var parts = text.Split(':', 4);
        if (parts.Length != 4 || parts[0] != "ch") return false;
        if (parts[1].Length is < 1 or > 3 || !byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var hash)) return false;
        if (parts[1] != hash.ToString(CultureInfo.InvariantCulture)) return false; // one text per id: no leading zeros
        if (!ChannelKeyId.IsValid(parts[2]) || !ConversationId.IsValidChannelName(parts[3])) return false;
        id = new KeyedConversationId(ConversationId.Channel(parts[3], hash), parts[2]);
        return true;
    }
}
