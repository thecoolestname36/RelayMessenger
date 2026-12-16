using System.Globalization;
using System.Text;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// A conversation as Relay Services identify it (keeps, leases, statuses, hub groups, access requests, push): a channel is
/// its name, 1-byte hash <b>and key id</b> (<see cref="ChannelKeyId"/>), a direct-message conversation is its two nodes.
/// <para>Text form: <c>ch:{hash}:{keyId}:{name}</c> (at most 56 characters; a name may contain <c>:</c>, so it is parsed
/// with a four-part split and the name last) or <c>dm:{lower node hex8}:{higher node hex8}</c>, as <see cref="ConversationId"/>.</para>
/// <para>Packet storage stays one bucket per <see cref="Bucket"/> (<c>(name, hash)</c>, or the DM pair): ingest sees no key.</para>
/// </summary>
public sealed record KeyedConversationId
{
    /// <summary>The longest text form accepted, as <see cref="ConversationId.TryParse"/>.</summary>
    public const int MaxLength = 64;

    private KeyedConversationId(ConversationId bucket, string? keyId)
    {
        Bucket = bucket;
        KeyId = keyId;
    }

    /// <summary>The packet-storage key: the channel's <c>(name, hash)</c>, or the DM pair.</summary>
    public ConversationId Bucket { get; }

    /// <summary>The channel's key id; null for a direct-message conversation.</summary>
    public string? KeyId { get; }

    public bool IsDirect => Bucket.IsDirect;
    public string? ChannelName => Bucket.ChannelName;
    public byte ChannelHash => Bucket.ChannelHash;
    public uint NodeA => Bucket.NodeA;
    public uint NodeB => Bucket.NodeB;

    /// <summary>True when this is a direct-message conversation that includes <paramref name="node"/>.</summary>
    public bool Includes(uint node) => Bucket.Includes(node);

    /// <summary>A channel with no encryption (its key id is <see cref="ChannelKeyId.Keyless"/> of its name): no history, no notifications.</summary>
    public bool IsKeyless => !IsDirect && KeyId == ChannelKeyId.Keyless(ChannelName!);

    /// <summary>A channel conversation. Throws for an invalid name or key id.</summary>
    public static KeyedConversationId Channel(string name, byte hash, string keyId)
    {
        if (!ChannelKeyId.IsValid(keyId)) throw new ArgumentException("Invalid key id.", nameof(keyId));
        return new KeyedConversationId(ConversationId.Channel(name, hash), keyId);
    }

    /// <summary>
    /// The channel conversation of <paramref name="name"/> with this expanded PSK (empty = no encryption): hash
    /// <c>xor(UTF-8 name) ^ xor(expanded PSK)</c>, as the firmware's, and <see cref="ChannelKeyId.Compute"/>.
    /// </summary>
    public static KeyedConversationId ForChannel(string name, ReadOnlySpan<byte> expandedPsk)
    {
        ArgumentNullException.ThrowIfNull(name);
        byte hash = 0;
        foreach (var b in Encoding.UTF8.GetBytes(name)) hash ^= b;
        foreach (var b in expandedPsk) hash ^= b;
        return Channel(name, hash, ChannelKeyId.Compute(name, expandedPsk));
    }

    /// <summary>The direct-message conversation between two different nodes (order does not matter).</summary>
    public static KeyedConversationId Direct(uint node1, uint node2) => new(ConversationId.Direct(node1, node2), null);

    public override string ToString()
        => IsDirect
            ? Bucket.ToString()
            : $"ch:{ChannelHash.ToString(CultureInfo.InvariantCulture)}:{KeyId}:{ChannelName}";

    /// <summary>Parses the text form; false for anything malformed, including the old <c>ch:{hash}:{name}</c> (never throws).</summary>
    public static bool TryParse(string? text, out KeyedConversationId id)
    {
        id = null!;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength) return false;
        if (text.StartsWith("dm:", StringComparison.Ordinal))
        {
            if (!ConversationId.TryParse(text, out var direct) || !direct.IsDirect) return false;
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
