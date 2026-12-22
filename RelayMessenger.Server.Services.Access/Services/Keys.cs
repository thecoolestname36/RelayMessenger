using System.Globalization;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>Text forms of keys and nodes, as <c>access.json</c> and the requests use them.</summary>
internal static class Keys
{
    /// <summary>The canonical base64 of a key given as text; null when it is not base64 of exactly 32 bytes.</summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var buffer = new byte[RelayIdentityProof.KeyLength + 8];
        if (!Convert.TryFromBase64String(text.Trim(), buffer, out var written) || written != RelayIdentityProof.KeyLength) return null;
        return Convert.ToBase64String(buffer, 0, written);
    }

    /// <summary>The node of a key given as canonical base64.</summary>
    public static uint NodeOf(string keyBase64) => MeshNodeNumber.FromPublicKey(Convert.FromBase64String(keyBase64));

    /// <summary>A node number as <c>!xxxxxxxx</c>.</summary>
    public static string NodeText(uint node) => "!" + node.ToString("x8", CultureInfo.InvariantCulture);
}
