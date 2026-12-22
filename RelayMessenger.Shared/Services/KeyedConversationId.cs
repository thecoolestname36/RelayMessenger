using System.Globalization;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// A conversation as Relay Services and the web app name it (keeps, leases, statuses, hub groups, access requests, push;
/// docs/no-server-keys-plan.md §2.1):
/// <list type="bullet">
/// <item>a channel: its name, 1-byte hash and key id (<see cref="ChannelKeyId"/>: its public signing key, or
/// <see cref="ChannelKeyId.Keyless"/>), text <c>ch:{hash}:{keyId}:{name}</c>. A name may contain <c>:</c>, so it is parsed
/// with a four-part split and the name last;</item>
/// <item>a DM: the two identity public keys, text <c>dm:{keyLo}:{keyHi}</c> (64 lower-case hex each, the lower first by
/// ordinal comparison). A DM by node numbers does not parse.</item>
/// </list>
/// <para>Who is a member: <see cref="MembershipRule"/>. Where its packets are stored: <see cref="Bucket"/>.</para>
/// </summary>
public sealed record KeyedConversationId
{
    /// <summary>The longest text form: a DM (132); a channel is at most 104.</summary>
    public const int MaxLength = ConversationId.MaxLength;

    private KeyedConversationId(ConversationId bucket, string? keyId)
    {
        Bucket = bucket;
        KeyId = keyId;
    }

    /// <summary>The storage bucket: a channel's <c>(name, hash)</c> (shared by every key of that name and hash), or the DM's key pair.</summary>
    public ConversationId Bucket { get; }

    /// <summary>The channel's key id; null for a DM.</summary>
    public string? KeyId { get; }

    public bool IsDirect => Bucket.IsDirect;
    public string? ChannelName => Bucket.ChannelName;
    public byte ChannelHash => Bucket.ChannelHash;

    /// <summary>For a DM the lower public key (64 lower-case hex); null for a channel.</summary>
    public string? KeyLo => Bucket.KeyLo;

    /// <summary>For a DM the higher public key (64 lower-case hex); null for a channel.</summary>
    public string? KeyHi => Bucket.KeyHi;

    /// <summary>A channel with no encryption (<see cref="ChannelKeyId.Keyless"/>): no history, no notifications, no member.</summary>
    public bool IsKeyless => !IsDirect && KeyId == ChannelKeyId.Keyless;

    /// <summary>A channel conversation. Throws for an invalid name or key id text.</summary>
    public static KeyedConversationId Channel(string name, byte hash, string keyId)
    {
        if (!ChannelKeyId.IsValid(keyId)) throw new ArgumentException("Invalid key id.", nameof(keyId));
        return new KeyedConversationId(ConversationId.Channel(name, hash), keyId);
    }

    /// <summary>The DM of two identity public keys (order does not matter). Throws as <see cref="ConversationId.DirectKeys"/>.</summary>
    public static KeyedConversationId Direct(ReadOnlySpan<byte> keyA, ReadOnlySpan<byte> keyB)
        => new(ConversationId.DirectKeys(keyA, keyB), null);

    /// <summary>A channel's public signing key: false for a DM, a keyless channel or a key id that is not a valid key.</summary>
    public bool TryGetChannelKey(out byte[] key)
    {
        if (IsDirect) { key = []; return false; }
        return ChannelKeyId.TryGetPublicKey(KeyId, out key);
    }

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
        => IsDirect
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
        if (text.StartsWith("dm:", StringComparison.Ordinal))
        {
            if (!ConversationId.TryParse(text, out var direct) || !direct.HasKeys) return false;
            id = new KeyedConversationId(direct, null);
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
