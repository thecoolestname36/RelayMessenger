using System.Buffers.Text;

namespace RelayMessenger.Client.Services;

/// <summary>Bytes in a link (channel invites, contact links and tokens): base64url without padding, as the Meshtastic apps write it.</summary>
internal static class LinkPayload
{
    public static string Encode(ReadOnlySpan<byte> bytes) => Base64Url.EncodeToString(bytes);

    /// <summary>
    /// Forgiving, since a link passes through chats, mail and hands: padding, the characters of plain base64, and a plus sign that
    /// became a space are read too. Throws <see cref="FormatException"/> for anything else.
    /// </summary>
    public static byte[] Decode(string text)
        => Base64Url.DecodeFromChars(text.Trim().Replace(' ', '-').Replace('+', '-').Replace('/', '_').TrimEnd('='));
}
