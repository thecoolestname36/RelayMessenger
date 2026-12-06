using System.Buffers.Binary;
using System.Text;

namespace RelayMessenger.Shared;

/// <summary>
/// Which conversation a mesh envelope belongs to, read from its plaintext headers only (topic, <c>ServiceEnvelope</c>
/// channel id, <c>MeshPacket</c> from/to/channel/id). The relay files stored packets by it and the web client uses the
/// same rule to tell which conversation a live packet is in, so both agree on conversation ids.
/// </summary>
public static class MeshEnvelope
{
    /// <summary>
    /// Reads the conversation, sender and id of an envelope without decoding or decrypting anything. False for anything
    /// that is not a readable envelope on an <c>msh/…/2/e/…</c> topic; never throws.
    /// </summary>
    public static bool TryRead(string topic, ReadOnlySpan<byte> payload, out ConversationId conversation, out uint from, out uint id)
    {
        conversation = null!;
        from = id = 0;
        if (topic is null || !topic.StartsWith("msh/", StringComparison.Ordinal)) return false;
        var marker = topic.IndexOf("/2/e/", StringComparison.Ordinal);
        if (marker < 0) return false;
        var rest = topic.AsSpan(marker + 5);
        var slash = rest.IndexOf('/');
        var topicChannel = slash < 0 ? rest : rest[..slash];

        // ServiceEnvelope: packet (1), channel_id (2); MeshPacket: from (1), to (2), channel (3), id (6).
        ReadOnlySpan<byte> packet = default;
        ReadOnlySpan<byte> channelId = default;
        var pos = 0;
        while (pos < payload.Length)
        {
            if (!TryReadVarint(payload, ref pos, out var tag)) return false;
            var field = tag >> 3;
            switch ((int)(tag & 7))
            {
                case 2:
                    if (!TryReadVarint(payload, ref pos, out var len) || len > (ulong)(payload.Length - pos)) return false;
                    var slice = payload.Slice(pos, (int)len);
                    if (field == 1) packet = slice;
                    else if (field == 2) channelId = slice;
                    pos += (int)len;
                    break;
                default:
                    if (!TrySkip(payload, ref pos, (int)(tag & 7))) return false;
                    break;
            }
        }
        if (packet.IsEmpty) return false;

        uint to = 0;
        uint channelVarint = 0;
        pos = 0;
        while (pos < packet.Length)
        {
            if (!TryReadVarint(packet, ref pos, out var tag)) return false;
            var field = tag >> 3;
            switch ((int)(tag & 7))
            {
                case 0:
                    if (!TryReadVarint(packet, ref pos, out var v)) return false;
                    if (field == 3) channelVarint = (uint)v;
                    break;
                case 5:
                    if (pos + 4 > packet.Length) return false;
                    var f32 = BinaryPrimitives.ReadUInt32LittleEndian(packet[pos..]);
                    if (field == 1) from = f32;
                    else if (field == 2) to = f32;
                    else if (field == 6) id = f32;
                    pos += 4;
                    break;
                default:
                    if (!TrySkip(packet, ref pos, (int)(tag & 7))) return false;
                    break;
            }
        }
        if (from == 0) return false;

        string name;
        try { name = Encoding.UTF8.GetString(channelId); }
        catch (ArgumentException) { return false; }

        if (topicChannel.SequenceEqual("PKI") || name == "PKI")
        {
            if (to == 0 || to == uint.MaxValue || to == from || from == uint.MaxValue) return false;
            conversation = ConversationId.Direct(from, to);
            return true;
        }
        if (!ConversationId.IsValidChannelName(name)) return false;
        conversation = ConversationId.Channel(name, (byte)(channelVarint & 0xFF));
        return true;
    }

    /// <summary>
    /// True when the packet's plaintext <c>priority</c> says it is background traffic (Meshtastic's MIN and BACKGROUND:
    /// NodeInfo, position and telemetry broadcasts), not a message someone wrote. The relay cannot read the payload, so
    /// this header is all it has to keep such packets from lighting a conversation's activity dot. Never throws.
    /// </summary>
    public static bool IsBackground(ReadOnlySpan<byte> payload)
    {
        const int MeshPacketField = 1, PriorityField = 11, BackgroundPriority = 10;
        var pos = 0;
        ReadOnlySpan<byte> packet = default;
        while (pos < payload.Length)
        {
            if (!TryReadVarint(payload, ref pos, out var tag)) return false;
            if ((int)(tag & 7) == 2)
            {
                if (!TryReadVarint(payload, ref pos, out var len) || len > (ulong)(payload.Length - pos)) return false;
                if ((tag >> 3) == MeshPacketField) packet = payload.Slice(pos, (int)len);
                pos += (int)len;
            }
            else if (!TrySkip(payload, ref pos, (int)(tag & 7))) return false;
        }
        pos = 0;
        while (pos < packet.Length)
        {
            if (!TryReadVarint(packet, ref pos, out var tag)) return false;
            if ((tag >> 3) == PriorityField && (int)(tag & 7) == 0)
                return TryReadVarint(packet, ref pos, out var priority) && priority is >= 1 and <= BackgroundPriority;
            if (!TrySkip(packet, ref pos, (int)(tag & 7))) return false;
        }
        return false;
    }

    private static bool TrySkip(ReadOnlySpan<byte> data, ref int pos, int wireType)
    {
        switch (wireType)
        {
            case 0: return TryReadVarint(data, ref pos, out _);
            case 1: if (pos + 8 > data.Length) return false; pos += 8; return true;
            case 2:
                if (!TryReadVarint(data, ref pos, out var len) || len > (ulong)(data.Length - pos)) return false;
                pos += (int)len;
                return true;
            case 5: if (pos + 4 > data.Length) return false; pos += 4; return true;
            default: return false;
        }
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64 && pos < data.Length; shift += 7)
        {
            var b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }
}
