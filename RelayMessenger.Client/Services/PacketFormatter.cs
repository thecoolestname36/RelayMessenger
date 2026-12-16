using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services.Mesh;

namespace RelayMessenger.Client.Services;

/// <summary>One received mesh packet, as shown in the Settings → Debug live stream.</summary>
public sealed record PacketLogEntry(
    DateTime TimeUtc,
    string Topic,
    string From,
    string FromName,
    string To,
    string ToName,
    uint PacketId,
    string Channel,
    uint HopLimit,
    uint HopStart,
    float RxSnr,
    int RxRssi,
    string Gateway,
    bool IsDecoded,
    string Port,
    string Summary,
    string DataText,
    string RawHex,
    bool Replayed = false);

/// <summary>
/// Formats a decoded inbound packet for the Settings → Debug live stream.
/// Pure and stateless: nothing is captured or stored outside the open debug view.
/// </summary>
public static class PacketFormatter
{
    /// <param name="replayed">The relay sent it as stored history (this tab asked for it), not live traffic.</param>
    public static PacketLogEntry Format(string topic, DecodedMeshPacket d, Func<uint, string> nameOf, bool replayed = false)
    {
        ArgumentNullException.ThrowIfNull(d);
        ArgumentNullException.ThrowIfNull(nameOf);
        var p = d.Packet;
        var broadcast = p.To == MeshPacketCodec.BroadcastAddress;
        return new PacketLogEntry(
            DateTime.UtcNow, topic,
            MeshPacketCodec.FormatNodeId(p.From), nameOf(p.From),
            broadcast ? "broadcast" : MeshPacketCodec.FormatNodeId(p.To), broadcast ? "" : nameOf(p.To),
            p.Id, d.IsPki ? "PKI" : d.ChannelName ?? "?",
            p.HopLimit, p.HopStart, p.RxSnr, p.RxRssi,
            d.Envelope.GatewayId, d.IsDecoded,
            d.Data is { } data ? data.Portnum.ToString() : IsPlaintext(d.Packet) ? "plaintext" : "encrypted",
            Summarize(d),
            d.Data?.ToString() ?? (IsPlaintext(p) ? p.ToString() : TruncatedPacketText(p)),
            // Raw envelope hex only for decoded packets; for undecryptable ones it would be mostly ciphertext.
            d.IsDecoded ? Convert.ToHexString(d.Envelope.ToByteArray()) : "",
            replayed);
    }

    private static bool IsPlaintext(MeshPacket packet) => packet.PayloadVariantCase == MeshPacket.PayloadVariantOneofCase.Decoded;

    /// <summary>How many ciphertext bytes to show for packets we cannot decrypt.</summary>
    public const int EncryptedPreviewBytes = 8;

    /// <summary>Short hex preview of a ciphertext: the first few bytes, then "…" and the total length.</summary>
    public static string TruncateCiphertext(ByteString encrypted)
    {
        ArgumentNullException.ThrowIfNull(encrypted);
        if (encrypted.Length == 0) return "(empty)";
        var shown = Convert.ToHexString(encrypted.Span[..Math.Min(EncryptedPreviewBytes, encrypted.Length)]);
        return encrypted.Length > EncryptedPreviewBytes ? $"{shown}… ({encrypted.Length} bytes)" : $"{shown} ({encrypted.Length} bytes)";
    }

    /// <summary>The packet header fields as protobuf text, with the encrypted payload replaced by a truncated preview.</summary>
    private static string TruncatedPacketText(MeshPacket packet)
    {
        var header = packet.Clone();
        header.Encrypted = ByteString.Empty;
        return $"{header}\nencrypted: {TruncateCiphertext(packet.Encrypted)}";
    }

    public static string Summarize(DecodedMeshPacket d)
    {
        if (d.Data is not { } data)
            return IsPlaintext(d.Packet) ? "plaintext, ignored" : $"encrypted, no matching key: {TruncateCiphertext(d.Packet.Encrypted)}";
        try
        {
            switch (data.Portnum)
            {
                case PortNum.TextMessageApp:
                    return data.Payload.ToStringUtf8();
                case PortNum.PositionApp:
                    var pos = Position.Parser.ParseFrom(data.Payload);
                    return $"{pos.LatitudeI / 1e7:F5}, {pos.LongitudeI / 1e7:F5}";
                case PortNum.NodeinfoApp:
                    var u = User.Parser.ParseFrom(data.Payload);
                    return $"{u.LongName} ({u.ShortName}), public key: {(u.PublicKey.Length > 0 ? "yes" : "no")}";
                default:
                    return $"{data.Payload.Length} bytes";
            }
        }
        catch (InvalidProtocolBufferException)
        {
            return "undecodable payload";
        }
    }
}
