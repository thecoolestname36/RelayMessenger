using System.Globalization;

namespace RelayMessenger.Shared;

/// <summary>
/// One conversation as the relay stores it: a channel (its name and 1-byte hash, both plain on the wire as
/// <c>ServiceEnvelope.channel_id</c> and <c>MeshPacket.channel</c>) or a direct-message conversation (the unordered pair
/// of node numbers on a <c>…/2/e/PKI/…</c> packet). The relay never needs a key to tell them apart.
/// <para>Text form (used in relay requests): <c>ch:{hash}:{name}</c> or <c>dm:{lower node hex8}:{higher node hex8}</c>.</para>
/// </summary>
public sealed record ConversationId
{
    /// <summary>Longest channel name accepted (Meshtastic allows 11 bytes; extra room for presets and future names).</summary>
    public const int MaxChannelNameLength = 32;

    /// <summary>The channel name, or null for a direct-message conversation.</summary>
    public string? ChannelName { get; }

    /// <summary>The channel hash (0..255); 0 for a direct-message conversation.</summary>
    public byte ChannelHash { get; }

    /// <summary>For a direct-message conversation the lower node number; 0 for a channel.</summary>
    public uint NodeA { get; }

    /// <summary>For a direct-message conversation the higher node number; 0 for a channel.</summary>
    public uint NodeB { get; }

    public bool IsDirect => ChannelName is null;

    private ConversationId(string? channelName, byte channelHash, uint nodeA, uint nodeB)
    {
        ChannelName = channelName;
        ChannelHash = channelHash;
        NodeA = nodeA;
        NodeB = nodeB;
    }

    /// <summary>A channel conversation. Throws if the name is empty, too long or has control characters.</summary>
    public static ConversationId Channel(string name, byte hash)
    {
        if (!IsValidChannelName(name)) throw new ArgumentException("Invalid channel name.", nameof(name));
        return new ConversationId(name, hash, 0, 0);
    }

    /// <summary>The direct-message conversation between two different nodes (order does not matter).</summary>
    public static ConversationId Direct(uint node1, uint node2)
    {
        if (node1 == node2) throw new ArgumentException("A direct-message conversation needs two different nodes.");
        if (node1 == 0 || node2 == 0 || node1 == uint.MaxValue || node2 == uint.MaxValue)
            throw new ArgumentException("Not a node number (0 or broadcast).");
        return new ConversationId(null, 0, Math.Min(node1, node2), Math.Max(node1, node2));
    }

    /// <summary>True when this conversation includes <paramref name="node"/> (direct messages only).</summary>
    public bool Includes(uint node) => IsDirect && (NodeA == node || NodeB == node);

    public static bool IsValidChannelName(string? name)
        => !string.IsNullOrEmpty(name) && name.Length <= MaxChannelNameLength && !name.Any(char.IsControl);

    public override string ToString()
        => IsDirect
            ? $"dm:{NodeA.ToString("x8", CultureInfo.InvariantCulture)}:{NodeB.ToString("x8", CultureInfo.InvariantCulture)}"
            : $"ch:{ChannelHash.ToString(CultureInfo.InvariantCulture)}:{ChannelName}";

    /// <summary>Parses the text form; false for anything malformed (never throws).</summary>
    public static bool TryParse(string? text, out ConversationId id)
    {
        id = null!;
        if (string.IsNullOrEmpty(text) || text.Length > 64) return false;
        var parts = text.Split(':', 3);
        if (parts.Length != 3) return false;
        switch (parts[0])
        {
            case "ch":
                if (!byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var hash)) return false;
                if (!IsValidChannelName(parts[2])) return false;
                id = new ConversationId(parts[2], hash, 0, 0);
                return true;
            case "dm":
                if (parts[1].Length != 8 || parts[2].Length != 8) return false;
                if (!uint.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var a)) return false;
                if (!uint.TryParse(parts[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b)) return false;
                if (a >= b || a == 0 || b == uint.MaxValue) return false; // must be normalized: lower first, two different real nodes
                id = new ConversationId(null, 0, a, b);
                return true;
            default:
                return false;
        }
    }
}
