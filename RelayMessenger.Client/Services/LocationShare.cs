using System.Globalization;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The text of a location share in a DM. A share is an ordinary text message that mentions the sender's own node
/// (<c>@!&lt;id&gt; shared their location</c>) and carries the position beside it; the words are the same on Meshtastic
/// radios and in other apps, which show the mention as a name. Pure text rules, no state.
/// </summary>
public static class LocationShare
{
    private const string Suffix = " shared their location";

    /// <summary>The wire text for a share by <paramref name="nodeNum"/>: <c>@!</c> + 8 lower-case hex digits + the words.</summary>
    public static string Text(uint nodeNum) => "@" + Mesh.MeshPacketCodec.FormatNodeId(nodeNum) + Suffix;

    /// <summary>
    /// Whether <paramref name="text"/> is a share by <paramref name="sender"/>: exactly the share text, mentioning the sender's
    /// own node. The id is compared as a number, so upper-case hex of the same id matches; anything else does not.
    /// </summary>
    public static bool IsShareBy(string? text, uint sender)
    {
        if (text is null || text.Length != 2 + 8 + Suffix.Length) return false;
        if (text[0] != '@' || text[1] != '!' || !text.EndsWith(Suffix, StringComparison.Ordinal)) return false;
        return uint.TryParse(text.AsSpan(2, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id) && id == sender;
    }

    /// <summary>The words a share shows: "You shared your location" for ours, else "{name} shared their location" (the caller names the node).</summary>
    public static string Words(string name, bool isOurs) => isOurs ? "You shared your location" : name + Suffix;

    /// <summary>What a tap on a share does, for the bubble's tooltip: "Open your node" / "Open {name}'s node".</summary>
    public static string OpensHint(string name, bool isOurs) => isOurs ? "Open your node" : $"Open {name}'s node";

    /// <summary>The bubble's accessible name: the words, then what a tap does.</summary>
    public static string OpensLabel(string name, bool isOurs) => $"{Words(name, isOurs)}. {OpensHint(name, isOurs)}";

    /// <summary>
    /// The precision a share goes out with: the position channel's bits when they are approximate (above 0, below precise), else
    /// the default 13. A precise or missing position channel never makes a share precise.
    /// </summary>
    public static int ApproximateBits(ChannelConfig? positionChannel)
    {
        if (positionChannel is null) return PositionPrecision.DefaultBits;
        var bits = PositionPrecision.WireBits(positionChannel);
        return bits > 0 && bits < PositionPrecision.Precise ? bits : PositionPrecision.DefaultBits;
    }
}
