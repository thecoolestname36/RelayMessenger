using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class PacketFormatterTests
{
    private readonly MeshChannel _chan = MeshChannel.FromBase64("LongFast", "AQ==");

    [Fact]
    public void Format_IgnoredPlaintext_SaysSo()
    {
        var pub = MeshPacketCodecTests.Plaintext(5, _chan, MeshPacketCodec.TextData("forged"));

        var e = PacketFormatter.Format(pub.Topic, MeshPacketCodec.TryDecode(pub.Payload, [_chan])!, _ => "");

        Assert.False(e.IsDecoded);
        Assert.Equal("plaintext", e.Port);
        Assert.Equal("plaintext, ignored", e.Summary);
    }

    [Fact]
    public void Format_DecodedText_ShowsTextAndNames()
    {
        var alice = MeshPacketCodecTests.NewIdentity();
        var pub = MeshPacketCodec.BuildChannelPacket("US", alice, _chan, MeshPacketCodec.TextData("hi there"));
        var decoded = MeshPacketCodec.TryDecode(pub.Payload, [_chan])!;

        var e = PacketFormatter.Format(pub.Topic, decoded, n => n == alice.NodeNum ? "Alice" : "");

        Assert.True(e.IsDecoded);
        Assert.Equal("TextMessageApp", e.Port);
        Assert.Equal("hi there", e.Summary);
        Assert.Equal(alice.UserId, e.From);
        Assert.Equal("Alice", e.FromName);
        Assert.Equal("broadcast", e.To);
        Assert.Equal("LongFast", e.Channel);
        Assert.Equal(pub.Topic, e.Topic);
    }

    [Fact]
    public void Format_MarksFetchedHistory()
    {
        var pub = MeshPacketCodec.BuildChannelPacket("US", MeshPacketCodecTests.NewIdentity(), _chan, MeshPacketCodec.TextData("old"));
        var decoded = MeshPacketCodec.TryDecode(pub.Payload, [_chan])!;

        Assert.False(PacketFormatter.Format(pub.Topic, decoded, _ => "").Replayed);
        Assert.True(PacketFormatter.Format(pub.Topic, decoded, _ => "", replayed: true).Replayed);
    }

    [Fact]
    public void Format_WithoutKey_ReportsEncrypted()
    {
        var pub = MeshPacketCodec.BuildChannelPacket("US", MeshPacketCodecTests.NewIdentity(), _chan, MeshPacketCodec.TextData("secret"));
        var decoded = MeshPacketCodec.TryDecode(pub.Payload, [])!;

        var e = PacketFormatter.Format(pub.Topic, decoded, _ => "");

        Assert.False(e.IsDecoded);
        Assert.Equal("encrypted", e.Port);
        Assert.StartsWith("encrypted, no matching key: ", e.Summary);
        Assert.Contains("bytes)", e.Summary);
        Assert.Empty(e.RawHex);
        // Ciphertext is truncated: only the preview is shown, never the full payload.
        var full = Convert.ToHexString(decoded.Packet.Encrypted.ToByteArray());
        Assert.DoesNotContain(full, e.Summary);
        Assert.DoesNotContain(full, e.DataText);
        Assert.Contains("encrypted: ", e.DataText);
        Assert.Contains("\"from\"", e.DataText);
    }

    [Fact]
    public void TruncateCiphertext_ShowsPreviewAndLength()
    {
        var bytes = Google.Protobuf.ByteString.CopyFrom(Enumerable.Range(0, 20).Select(i => (byte)i).ToArray());
        Assert.Equal("0001020304050607… (20 bytes)", PacketFormatter.TruncateCiphertext(bytes));
        Assert.Equal("0A0B (2 bytes)", PacketFormatter.TruncateCiphertext(Google.Protobuf.ByteString.CopyFrom(10, 11)));
    }

    [Fact]
    public void Format_Position_ShowsDecimalDegrees()
    {
        var pub = MeshPacketCodec.BuildChannelPacket("US", MeshPacketCodecTests.NewIdentity(), _chan, MeshPacketCodec.PositionData(45.5, -122.25));
        var decoded = MeshPacketCodec.TryDecode(pub.Payload, [_chan])!;

        Assert.Equal("45.50000, -122.25000", PacketFormatter.Format(pub.Topic, decoded, _ => "").Summary);
    }
}
