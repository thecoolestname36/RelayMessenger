using System.Globalization;
using System.Text;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Meshtastic limits its texts in UTF-8 bytes: the firmware decodes a name or a waypoint into fixed buffers and drops the whole
/// packet when one does not fit.
/// </summary>
public static class Utf8Text
{
    public static int ByteCount(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);

    /// <summary>The trimmed text, cut to at most <paramref name="maxBytes"/> without splitting a character (or emoji).</summary>
    public static string Cut(string? text, int maxBytes)
    {
        text = text?.Trim() ?? string.Empty;
        if (ByteCount(text) <= maxBytes) return text;
        var sb = new StringBuilder();
        var used = 0;
        var e = StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            var element = e.GetTextElement();
            used += ByteCount(element);
            if (used > maxBytes) break;
            sb.Append(element);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary><see cref="Cut"/> for text on one line that others sent: control characters go first.</summary>
    public static string CutLine(string? text, int maxBytes)
        => Cut(text is not null && text.Any(char.IsControl) ? new string(text.Where(c => !char.IsControl(c)).ToArray()) : text, maxBytes);
}
