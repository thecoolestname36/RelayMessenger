namespace RelayMessenger.Client.Services;

/// <summary>The wording for a position that came in a message (the map popup and the node page share it).</summary>
public static class PositionSourceText
{
    /// <summary>The node's name as the node page names it: long name, else short name, else the !id.</summary>
    public static string NameOf(uint node, string? longName, string? shortName)
        => !string.IsNullOrWhiteSpace(longName) ? longName : !string.IsNullOrWhiteSpace(shortName) ? shortName : $"!{node:x8}";

    public static string SharedInDm(string name) => $"Shared in your messages with {name}";

    public static string SharedInDm(uint node, string? longName, string? shortName) => SharedInDm(NameOf(node, longName, shortName));

    /// <summary>The same row on our own node's page: the position is the one we last shared in a message.</summary>
    public const string SharedByYou = "You shared this in a message";

    /// <summary>What "Show on map" asks for: a DM position needs no channel checked (null channel, <see cref="MapTarget.InDm"/>).</summary>
    public static MapTarget? TargetFor(uint node, bool isMe, bool hasOwn, PositionSource? pin)
    {
        if (isMe) return hasOwn ? new MapTarget(node, null) : null;
        if (pin is not { } p) return null;
        return p.InDm ? new MapTarget(node, null, InDm: true) : new MapTarget(node, p.Channel);
    }
}
