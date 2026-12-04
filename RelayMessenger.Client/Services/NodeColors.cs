namespace RelayMessenger.Client.Services;

/// <summary>
/// A node's colour, as in Meshtastic-Android <c>NodeColors.nodeColorsFromNum</c>: the background is the node number's
/// low 24 bits as RGB, the text black or white by perceived brightness. <c>googleMaps.js</c> <c>nodeColors()</c> uses
/// the same formula, so list avatars match the map chips.
/// </summary>
public static class NodeColors
{
    public static (string Background, string Foreground) For(uint nodeNum)
    {
        var r = (int)((nodeNum >> 16) & 0xff);
        var g = (int)((nodeNum >> 8) & 0xff);
        var b = (int)(nodeNum & 0xff);
        var brightness = (r * 0.299 + g * 0.587 + b * 0.114) / 255;
        return ($"rgb({r},{g},{b})", brightness > 0.5 ? "#000" : "#fff");
    }

    /// <summary>Inline CSS custom properties for <c>.app-avatar-node</c>.</summary>
    public static string Style(uint nodeNum)
    {
        var (bg, fg) = For(nodeNum);
        return $"--node-bg:{bg};--node-fg:{fg}";
    }
}
