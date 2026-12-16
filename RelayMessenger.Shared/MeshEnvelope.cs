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
        var ok = TryReadHeader(topic, payload, out var header);
        conversation = ok ? header.Conversation : null!;
        from = ok ? header.From : 0;
        id = ok ? header.Id : 0;
        return ok;
    }

    /// <summary>
    /// <see cref="TryRead"/> plus the packet's <c>to</c> and whether it carries the <c>encrypted</c> payload (Relay Services
    /// store and alert on encrypted packets only: docs/relay-services-plan.md §0). Never throws.
    /// </summary>
    public static bool TryReadHeader(string topic, ReadOnlySpan<byte> payload, out MeshEnvelopeHeader header)
    {
        header = null!;
        uint from = 0, id = 0;
        var encrypted = false;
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
                    if ((tag & 7) == 2 && field == 5) encrypted = true; // MeshPacket.encrypted; decoded (4) is plaintext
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
            header = new MeshEnvelopeHeader(ConversationId.Direct(from, to), from, to, id, encrypted);
            return true;
        }
        if (!ConversationId.IsValidChannelName(name)) return false;
        header = new MeshEnvelopeHeader(ConversationId.Channel(name, (byte)(channelVarint & 0xFF)), from, to, id, encrypted);
        return true;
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

/// <summary>
/// The plaintext headers of a mesh envelope (<see cref="MeshEnvelope.TryReadHeader"/>). <paramref name="Encrypted"/>: the
/// packet carries the <c>encrypted</c> field (a radio's form, also for a channel with no key); false for <c>decoded</c>
/// (plaintext uploaded by a gateway with MQTT encryption off, whose <c>channel</c> is a slot index, not the hash).
/// </summary>
public sealed record MeshEnvelopeHeader(ConversationId Conversation, uint From, uint To, uint Id, bool Encrypted);
