using System.Globalization;

namespace RelayMessenger.Shared;

/// <summary>
/// A storage bucket: where History files a packet (docs/no-server-keys-plan.md §2.1, §2.7). One of
/// <list type="bullet">
/// <item>a channel's Broadcast side: its name and 1-byte hash, both plain on the wire as <c>ServiceEnvelope.channel_id</c> and
/// <c>MeshPacket.channel</c>;</item>
/// <item>a channel's Direct side: its channel id (<see cref="DirectChannel"/>), which stands in every topic of it;</item>
/// <item>a DM by its two identity public keys (<see cref="DirectKeys"/>), for what a proven web session sent;</item>
/// <item>a DM by its two node numbers (<see cref="Direct"/>), for a <c>…/2/e/PKI/…</c> packet that carries no key (a
/// radio's). No client names this form and no request accepts it.</item>
/// </list>
/// <para>Text form: <c>ch:{hash}:{name}</c>, <c>dc:{channel id hex64}</c>, <c>dm:{lower key hex64}:{higher key hex64}</c> (ordinal) or
/// <c>dm:{lower node hex8}:{higher node hex8}</c>.</para>
/// </summary>
public sealed record ConversationId
{
    /// <summary>Longest channel name accepted (Meshtastic allows 11 bytes; extra room for presets and future names).</summary>
    public const int MaxChannelNameLength = 32;

    /// <summary>Length of a public key in the key-pair form: 32 bytes as lower-case hex.</summary>
    public const int KeyHexLength = 64;

    /// <summary>The longest text form: the key-pair DM.</summary>
    public const int MaxLength = 3 + KeyHexLength + 1 + KeyHexLength;

    /// <summary>The name of a channel's Broadcast side; null otherwise.</summary>
    public string? ChannelName { get; }

    /// <summary>The hash (0..255) of a channel's Broadcast side; 0 otherwise.</summary>
    public byte ChannelHash { get; }

    /// <summary>The channel id of a channel's Direct side (64 lower-case hex); null otherwise.</summary>
    public string? ChannelId { get; }

    /// <summary>For a node-pair DM the lower node number; 0 otherwise.</summary>
    public uint NodeA { get; }

    /// <summary>For a node-pair DM the higher node number; 0 otherwise.</summary>
    public uint NodeB { get; }

    /// <summary>For a key-pair DM the lower public key (64 lower-case hex, ordinal order); null otherwise.</summary>
    public string? KeyLo { get; }

    /// <summary>For a key-pair DM the higher public key (64 lower-case hex); null otherwise.</summary>
    public string? KeyHi { get; }

    /// <summary>A message conversation between two people; false for both sides of a channel.</summary>
    public bool IsMessage => ChannelName is null && ChannelId is null;

    /// <summary>A DM named by its two public keys.</summary>
    public bool HasKeys => KeyLo is not null;

    private ConversationId(string? channelName, byte channelHash, uint nodeA, uint nodeB, string? keyLo, string? keyHi, string? channelId = null)
    {
        ChannelId = channelId;
        ChannelName = channelName;
        ChannelHash = channelHash;
        NodeA = nodeA;
        NodeB = nodeB;
        KeyLo = keyLo;
        KeyHi = keyHi;
    }

    /// <summary>A channel bucket. Throws if the name is empty, too long or has control characters.</summary>
    public static ConversationId Channel(string name, byte hash)
    {
        if (!IsValidChannelName(name)) throw new ArgumentException("Invalid channel name.", nameof(name));
        return new ConversationId(name, hash, 0, 0, null, null);
    }

    /// <summary>The bucket of a Direct channel. Throws for anything but a channel id's text form (64 lower-case hex).</summary>
    public static ConversationId DirectChannel(string channelId)
    {
        if (!IsLowerHex(channelId)) throw new ArgumentException("Not a channel id.", nameof(channelId));
        return new ConversationId(null, 0, 0, 0, null, null, channelId);
    }

    /// <summary>The node-pair DM bucket of two different nodes (order does not matter): a packet that carries no key.</summary>
    public static ConversationId Direct(uint node1, uint node2)
    {
        if (node1 == node2) throw new ArgumentException("A direct-message conversation needs two different nodes.");
        if (node1 == 0 || node2 == 0 || node1 == uint.MaxValue || node2 == uint.MaxValue)
            throw new ArgumentException("Not a node number (0 or broadcast).");
        return new ConversationId(null, 0, Math.Min(node1, node2), Math.Max(node1, node2), null, null);
    }

    /// <summary>
    /// The key-pair DM of two identity public keys (32 bytes each, order does not matter). Throws when a key is not 32 bytes,
    /// or when the two keys have one node number or an unusable one: the mesh cannot address such a DM.
    /// </summary>
    public static ConversationId DirectKeys(ReadOnlySpan<byte> keyA, ReadOnlySpan<byte> keyB)
    {
        if (keyA.Length != 32 || keyB.Length != 32) throw new ArgumentException("A public key is 32 bytes.");
        var a = Convert.ToHexStringLower(keyA);
        var b = Convert.ToHexStringLower(keyB);
        var (lo, hi) = string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
        if (!AreDirectKeys(lo, hi)) throw new ArgumentException("Two keys with one node number, or an unusable one, name no DM.");
        return new ConversationId(null, 0, 0, 0, lo, hi);
    }

    /// <summary>True when this is a key-pair DM and <paramref name="key"/> is one of its two keys.</summary>
    public bool IncludesKey(ReadOnlySpan<byte> key)
    {
        if (!HasKeys || key.Length != 32) return false;
        var hex = Convert.ToHexStringLower(key);
        return hex == KeyLo || hex == KeyHi;
    }

    /// <summary>For a key-pair DM, the node-pair bucket of its two keys' node numbers (where a radio's packets of it are filed); null otherwise.</summary>
    public ConversationId? NodeBucket
        => HasKeys ? Direct(MeshNodeNumber.FromPublicKey(Convert.FromHexString(KeyLo!)), MeshNodeNumber.FromPublicKey(Convert.FromHexString(KeyHi!))) : null;

    public static bool IsValidChannelName(string? name)
        => !string.IsNullOrEmpty(name) && name.Length <= MaxChannelNameLength && !name.Any(char.IsControl);

    public override string ToString()
        => ChannelName is not null
            ? $"ch:{ChannelHash.ToString(CultureInfo.InvariantCulture)}:{ChannelName}"
            : ChannelId is not null
            ? $"dc:{ChannelId}"
            : HasKeys
                ? $"dm:{KeyLo}:{KeyHi}"
                : $"dm:{NodeA.ToString("x8", CultureInfo.InvariantCulture)}:{NodeB.ToString("x8", CultureInfo.InvariantCulture)}";

    /// <summary>Parses the text form; false for anything malformed or not normalised (never throws).</summary>
    public static bool TryParse(string? text, out ConversationId id)
    {
        id = null!;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength) return false;
        if (text.StartsWith("dc:", StringComparison.Ordinal))
        {
            if (!IsLowerHex(text[3..])) return false;
            id = DirectChannel(text[3..]);
            return true;
        }
        var parts = text.Split(':', 3);
        if (parts.Length != 3) return false;
        switch (parts[0])
        {
            case "ch":
                if (!byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var hash)) return false;
                if (!IsValidChannelName(parts[2])) return false;
                id = new ConversationId(parts[2], hash, 0, 0, null, null);
                return true;
            case "dm" when parts[1].Length == 8 && parts[2].Length == 8:
                if (!uint.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var a)) return false;
                if (!uint.TryParse(parts[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b)) return false;
                if (a >= b || a == 0 || b == uint.MaxValue) return false; // must be normalized: lower first, two different real nodes
                id = new ConversationId(null, 0, a, b, null, null);
                return true;
            case "dm" when parts[1].Length == KeyHexLength && parts[2].Length == KeyHexLength:
                if (!IsLowerHex(parts[1]) || !IsLowerHex(parts[2]) || string.CompareOrdinal(parts[1], parts[2]) >= 0) return false;
                if (!AreDirectKeys(parts[1], parts[2])) return false;
                id = new ConversationId(null, 0, 0, 0, parts[1], parts[2]);
                return true;
            default:
                return false;
        }
    }

    /// <summary>True for exactly 64 lower-case hex digits.</summary>
    internal static bool IsLowerHex(string? text)
        => text is { Length: KeyHexLength } && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool AreDirectKeys(string lo, string hi)
    {
        if (lo == hi) return false;
        var nodeLo = MeshNodeNumber.FromPublicKey(Convert.FromHexString(lo));
        var nodeHi = MeshNodeNumber.FromPublicKey(Convert.FromHexString(hi));
        return nodeLo != nodeHi && MeshNodeNumber.IsUsable(nodeLo) && MeshNodeNumber.IsUsable(nodeHi);
    }
}
