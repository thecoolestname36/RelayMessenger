using System.Text;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.RelayBroker.Broker;

/// <summary>
/// Whether a web app's envelope is what its topic says, on a relay that asks Relay Services (docs/approvals-contract.md §2.2, step
/// 2b). A radio acts on the envelope and never looks at the topic, so the question may only be asked about an envelope that every
/// reader reads the same way.
/// </summary>
public static class BroadcastEnvelope
{
    private const int Varint = 0, LengthDelimited = 2, Fixed32 = 5;

    /// <summary>
    /// True for an envelope that can be read (<see cref="MeshEnvelope.TryReadHeader"/>), names the channel of its topic, byte for byte
    /// (<c>PKI</c> for a sealed message), and carries an <c>encrypted</c> payload, not an open (<c>decoded</c>) one. A field that
    /// decides any of this must stand there once and in its own form: where one is repeated, a radio and the relay may each take
    /// another. A sealed message has no channel hash (0): a radio tries a packet that has one with its channels, whatever the envelope says,
    /// so the approval of a conversation would let a packet pass on a channel nobody approved. No web app sends such a packet. Never throws.
    /// </summary>
    public static bool TryRead(string topic, ReadOnlySpan<byte> payload, out MeshEnvelopeHeader header)
        => MeshEnvelope.TryReadHeader(topic, payload, out header) && header.Encrypted
           && MeshTopic.TryParse(topic, out var channel)
           && TryReadEnvelope(payload, out var packet, out var named)
           && named.SequenceEqual(Encoding.UTF8.GetBytes(channel.ToString()))
           && IsUnambiguous(packet, channelAllowed: !channel.SequenceEqual(MeshTopic.PkiChannel));

    /// <summary><c>ServiceEnvelope</c>: <c>packet</c> (1) and <c>channel_id</c> (2), each exactly once.</summary>
    private static bool TryReadEnvelope(ReadOnlySpan<byte> envelope, out ReadOnlySpan<byte> packet, out ReadOnlySpan<byte> channel)
    {
        packet = channel = default;
        var seen = 0;
        while (!envelope.IsEmpty)
        {
            if (!TryReadField(ref envelope, out var field, out var form, out _, out var bytes)) return false;
            if (field is not (1 or 2)) continue;
            if (form != LengthDelimited || !IsFirst(ref seen, field)) return false;
            if (field == 1) packet = bytes;
            else channel = bytes;
        }
        return seen == 0b110;
    }

    /// <summary><c>MeshPacket</c>: <c>from</c> (1), <c>to</c> (2), <c>channel</c> (3, one byte, and 0 where none is allowed), <c>encrypted</c> (5) and <c>id</c> (6) at most once, <c>decoded</c> (4) never.</summary>
    private static bool IsUnambiguous(ReadOnlySpan<byte> packet, bool channelAllowed)
    {
        var seen = 0;
        while (!packet.IsEmpty)
        {
            if (!TryReadField(ref packet, out var field, out var form, out var number, out _)) return false;
            if (field > 6) continue;
            var expected = field switch { 1 or 2 or 6 => Fixed32, 3 => Varint, 5 => LengthDelimited, _ => -1 };
            if (form != expected || !IsFirst(ref seen, field) || (field == 3 && number > (channelAllowed ? byte.MaxValue : 0u))) return false;
        }
        return true;
    }

    private static bool IsFirst(ref int seen, uint field)
    {
        var bit = 1 << (int)field;
        if ((seen & bit) != 0) return false;
        seen |= bit;
        return true;
    }

    /// <summary>Takes one protobuf field off <paramref name="data"/>. False for a tag over 32 bits, too: readers cut one off differently.</summary>
    private static bool TryReadField(scoped ref ReadOnlySpan<byte> data, out uint field, out int form, out ulong number, out ReadOnlySpan<byte> bytes)
    {
        (field, form, number) = (0, 0, 0);
        bytes = default;
        if (!TryReadVarint(ref data, out var tag) || tag > uint.MaxValue) return false;
        (field, form) = ((uint)tag >> 3, (int)(tag & 7));
        ulong length;
        switch (form)
        {
            case Varint: return TryReadVarint(ref data, out number);
            case LengthDelimited: if (!TryReadVarint(ref data, out length)) return false; break;
            case Fixed32: length = 4; break;
            case 1: length = 8; break;
            default: return false;
        }
        if (length > (ulong)data.Length) return false;
        bytes = data[..(int)length];
        data = data[(int)length..];
        return true;
    }

    private static bool TryReadVarint(scoped ref ReadOnlySpan<byte> data, out ulong value)
    {
        value = 0;
        for (var i = 0; i < 10 && i < data.Length; i++)
        {
            value |= (ulong)(data[i] & 0x7F) << (7 * i);
            if ((data[i] & 0x80) != 0) continue;
            data = data[(i + 1)..];
            return true;
        }
        return false;
    }
}
