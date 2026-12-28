using System.Buffers.Binary;
using System.Buffers.Text;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// From when somebody is served a channel's stored history (docs/history-link-plan.md): a time the server signed. The app keeps it and shows it
/// with everything it asks; the server recognises its own signature and keeps nothing. What the app already has is its own business: it asks
/// "after" any time it likes and is served from the later of the two.
/// <para>
/// There are two kinds. One is for a <b>member</b>: it names their identity key too, so it is worth nothing to anybody else. The other is in a
/// <b>link</b> and good for whoever has it (<see cref="ForAnyone"/>); the server gives a member's own for it.
/// </para>
/// <para>
/// 24 bytes, base64url: the kind (1), the relay time in ms after which everything is served (7, big-endian) and the server's MAC (16). The channel
/// and the member are not in it, because whoever shows it names and proves both. An app can read the time, and not make one.
/// </para>
/// </summary>
/// <param name="ForAnyone">A link's; else one member's.</param>
/// <param name="AfterMs">The relay time (Unix ms) after which everything is served.</param>
/// <param name="Text">The stamp as it travels.</param>
public sealed record HistoryStamp(bool ForAnyone, long AfterMs, string Text)
{
    /// <summary>The kind and the time: what the MAC is made over, beside the channel and the member.</summary>
    public const int HeadLength = 8;

    /// <summary>The server's MAC, cut to 128 bits: it can only be guessed by asking the server.</summary>
    public const int MacLength = 16;

    /// <summary>Characters of <see cref="Text"/>.</summary>
    public const int TextLength = 32;

    private const byte Member = 1, Link = 2;
    private const long MaxTimeMs = (1L << 56) - 1;

    /// <summary>The first bytes of a stamp. Throws for a time that does not fit.</summary>
    public static byte[] Head(bool forAnyone, long afterMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterMs);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(afterMs, MaxTimeMs);
        var head = new byte[HeadLength];
        BinaryPrimitives.WriteInt64BigEndian(head, afterMs);
        head[0] = forAnyone ? Link : Member;
        return head;
    }

    /// <summary>A stamp from its head and the server's MAC.</summary>
    public static HistoryStamp Of(bool forAnyone, long afterMs, ReadOnlySpan<byte> mac)
    {
        if (mac.Length != MacLength) throw new ArgumentException($"A stamp's MAC is {MacLength} bytes.", nameof(mac));
        return new HistoryStamp(forAnyone, afterMs, Base64Url.EncodeToString([.. Head(forAnyone, afterMs), .. mac]));
    }

    /// <summary>Reads a stamp's form: whether the server signed it, only the server can tell. Never throws.</summary>
    public static bool TryParse(string? text, out HistoryStamp stamp)
    {
        stamp = null!;
        if (!TryDecode(text, out var raw) || raw[0] is not (Member or Link)) return false;
        var forAnyone = raw[0] == Link;
        raw[0] = 0;
        stamp = new HistoryStamp(forAnyone, BinaryPrimitives.ReadInt64BigEndian(raw), text!);
        return true;
    }

    /// <summary>The MAC of this stamp's text.</summary>
    public byte[] Mac() => TryDecode(Text, out var raw) ? raw[HeadLength..] : [];

    private static bool TryDecode(string? text, out byte[] raw)
    {
        raw = new byte[HeadLength + MacLength];
        return text is { Length: TextLength } && Base64Url.IsValid(text, out var length) && length == raw.Length && Base64Url.TryDecodeFromChars(text, raw, out _);
    }
}
