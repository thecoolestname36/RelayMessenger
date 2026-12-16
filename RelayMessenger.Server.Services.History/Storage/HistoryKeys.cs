using System.Globalization;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>Text forms of identity keys (X25519 public, base64) and node numbers (<c>!xxxxxxxx</c>).</summary>
internal static class HistoryKeys
{
    private const int KeyLength = 32;

    /// <summary>The canonical base64 of a 32-byte public key; null when the text is not base64 of exactly 32 bytes.</summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var buffer = new byte[KeyLength + 8];
        if (!Convert.TryFromBase64String(text.Trim(), buffer, out var written) || written != KeyLength) return null;
        return Convert.ToBase64String(buffer, 0, written);
    }

    public static uint NodeOf(string keyBase64) => MeshNodeNumber.FromPublicKey(Convert.FromBase64String(keyBase64));

    public static string Node(uint node) => "!" + node.ToString("x8", CultureInfo.InvariantCulture);

    public static bool TryParseNode(string? text, out uint node)
    {
        node = 0;
        return text is { Length: 9 } && text[0] == '!'
            && uint.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out node);
    }
}
