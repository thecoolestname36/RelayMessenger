using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MeshPacketCodecTests
{
    /// <summary>A new identity; like every real one, its node number is its key's.</summary>
    internal static MeshIdentity NewIdentity()
    {
        var id = MeshIdentity.FromPrivateKey(MeshCrypto.GenerateKeyPair().PrivateKey, "", "");
        return id with { LongName = "Node " + id.UserId, ShortName = id.UserId[^4..] };
    }

    /// <summary>
    /// A channel packet that says it is from <paramref name="from"/>, as anyone on the mesh can send (a packet's sender is
    /// not authenticated). Our own identity can never build one, so tests of forgeries use this.
    /// </summary>
    internal static MeshPublish ForgedChannelPacket(string region, uint from, MeshChannel channel, Data data)
    {
        var id = MeshCrypto.NewPacketId();
        data.Bitfield |= 1;
        var packet = new MeshPacket { From = from, To = MeshPacketCodec.BroadcastAddress, Id = id, HopLimit = 3, HopStart = 3, Channel = channel.Hash,
            Encrypted = ByteString.CopyFrom(MeshCrypto.TransformChannel(data.ToByteArray(), channel.Key, from, id)) };
        return Envelope(MeshPacketCodec.EnvelopeTopic(region, channel.Name, from), packet, channel.Name, from);
    }

    /// <summary>A DM that says it is from <paramref name="from"/> but is sealed (and carries the key) of <paramref name="keys"/>.</summary>
    internal static MeshPublish ForgedPkiPacket(string region, uint from, MeshIdentity keys, uint to, byte[] recipientPublicKey, Data data)
    {
        var id = MeshCrypto.NewPacketId();
        data.Bitfield |= 1;
        var packet = new MeshPacket { From = from, To = to, Id = id, HopLimit = 3, HopStart = 3, PkiEncrypted = true,
            PublicKey = ByteString.CopyFrom(keys.PublicKey),
            Encrypted = ByteString.CopyFrom(MeshCrypto.EncryptPki(keys.PrivateKey, recipientPublicKey, data.ToByteArray(), id, from)) };
        return Envelope(MeshPacketCodec.EnvelopeTopic(region, MeshPacketCodec.PkiChannelId, from), packet, MeshPacketCodec.PkiChannelId, from);
    }

    /// <summary>A NodeInfo announcing <paramref name="publicKey"/> for <paramref name="node"/>.</summary>
    internal static Data NodeInfoFor(uint node, byte[] publicKey) => new()
    {
        Portnum = PortNum.NodeinfoApp,
        Payload = new User { Id = MeshPacketCodec.FormatNodeId(node), LongName = "Forger", ShortName = "FRG", HwModel = HardwareModel.Portduino,
            PublicKey = ByteString.CopyFrom(publicKey) }.ToByteString(),
    };

    private static MeshPublish Envelope(string topic, MeshPacket packet, string channelId, uint gateway)
        => new(topic, new ServiceEnvelope { Packet = packet, ChannelId = channelId, GatewayId = MeshPacketCodec.FormatNodeId(gateway) }.ToByteArray(), packet);

    private static readonly MeshChannel LongFast = MeshChannel.FromBase64("LongFast", "AQ==");

    [Fact]
    public void Text_RoundTrips_WithTopicAndHash()
    {
        var me = NewIdentity();
        var pub = MeshPacketCodec.BuildChannelPacket("US", me, LongFast, MeshPacketCodec.TextData("hi"));

        Assert.Equal($"msh/US/2/e/LongFast/{me.UserId}", pub.Topic);
        Assert.Equal(8u, pub.Packet.Channel);

        var d = MeshPacketCodec.TryDecode(pub.Payload, [LongFast]);
        Assert.NotNull(d);
        Assert.True(d!.IsDecoded);
        Assert.Equal("LongFast", d.ChannelName);
        Assert.Equal("hi", d.Data!.Payload.ToStringUtf8());
        Assert.Equal(PortNum.TextMessageApp, d.Data.Portnum);
        Assert.True((d.Data.Bitfield & MeshPacketCodec.BitfieldOkToMqtt) != 0);
    }

    [Fact]
    public void Position_And_NodeInfo_RoundTrip()
    {
        var me = NewIdentity();
        var pos = MeshPacketCodec.BuildChannelPacket("US", me, LongFast, MeshPacketCodec.PositionData(40.5, -74.25, 12));
        var d = MeshPacketCodec.TryDecode(pos.Payload, [LongFast])!;
        var p = Position.Parser.ParseFrom(d.Data!.Payload);
        Assert.Equal(405000000, p.LatitudeI);
        Assert.Equal(-742500000, p.LongitudeI);

        var info = MeshPacketCodec.BuildChannelPacket("US", me, LongFast, MeshPacketCodec.NodeInfoData(me));
        var d2 = MeshPacketCodec.TryDecode(info.Payload, [LongFast])!;
        var u = User.Parser.ParseFrom(d2.Data!.Payload);
        Assert.Equal(me.PublicKey, u.PublicKey.ToByteArray());
        Assert.Equal(me.UserId, u.Id);
        Assert.Equal(Config.Types.DeviceConfig.Types.Role.ClientMute, u.Role); // a browser never rebroadcasts
    }

    [Fact]
    public void WrongKey_IsNotDecoded()
    {
        var me = NewIdentity();
        var pub = MeshPacketCodec.BuildChannelPacket("US", me, LongFast, MeshPacketCodec.TextData("hi"));
        var other = MeshChannel.FromBase64("LongFast", Convert.ToBase64String(new byte[16]));
        var d = MeshPacketCodec.TryDecode(pub.Payload, [other]);
        Assert.NotNull(d);
        Assert.False(d!.IsDecoded);
    }

    [Fact]
    public void KeylessChannel_UsesDecodedVariant()
    {
        var me = NewIdentity();
        var open = MeshChannel.FromBase64("Open", "");
        var pub = MeshPacketCodec.BuildChannelPacket("US", me, open, MeshPacketCodec.TextData("plain"));
        Assert.Equal(MeshPacket.PayloadVariantOneofCase.Decoded, pub.Packet.PayloadVariantCase);
        var d = MeshPacketCodec.TryDecode(pub.Payload, [open])!;
        Assert.True(d.IsDecoded);
    }

    /// <summary>A plaintext packet, which anyone who can publish to the topic can write.</summary>
    internal static MeshPublish Plaintext(uint from, MeshChannel claimed, Data data, uint to = MeshPacketCodec.BroadcastAddress, uint id = 77)
    {
        var packet = new MeshPacket { From = from, To = to, Id = id, HopLimit = 3, HopStart = 3, Channel = claimed.Hash, Decoded = data };
        return Envelope(MeshPacketCodec.EnvelopeTopic("US", claimed.Name, from), packet, claimed.Name, from);
    }

    [Fact]
    public void Plaintext_OnAChannelWithAKey_IsNotRead()
    {
        var d = MeshPacketCodec.TryDecode(Plaintext(5, LongFast, MeshPacketCodec.TextData("forged")).Payload, [LongFast])!;
        Assert.False(d.IsDecoded);
    }

    [Fact]
    public void Plaintext_OnAChannelWeDoNotHave_IsNotRead()
    {
        var open = MeshChannel.FromBase64("Open", "");
        Assert.False(MeshPacketCodec.TryDecode(Plaintext(5, open, MeshPacketCodec.TextData("x")).Payload, [LongFast])!.IsDecoded);
    }

    [Fact]
    public void Plaintext_AddressedText_IsNeverRead_ButOtherAddressedKindsOfAnOpenChannelAre()
    {
        var open = MeshChannel.FromBase64("Open", "");
        var dm = Plaintext(5, open, MeshPacketCodec.TextData("forged"), to: 9);
        Assert.False(MeshPacketCodec.TryDecode(dm.Payload, [open])!.IsDecoded);
        var routing = Plaintext(5, open, new Data { Portnum = PortNum.RoutingApp }, to: 9);
        Assert.True(MeshPacketCodec.TryDecode(routing.Payload, [open])!.IsDecoded);
    }

    [Fact]
    public void Pki_RoundTrips_BetweenIdentities_AndIgnoresOthers()
    {
        var a = NewIdentity();
        var b = NewIdentity();
        var c = NewIdentity();
        var pub = MeshPacketCodec.BuildPkiPacket("US", a, b.NodeNum, b.PublicKey, MeshPacketCodec.TextData("dm"));
        Assert.Equal($"msh/US/2/e/PKI/{a.UserId}", pub.Topic);

        var d = MeshPacketCodec.TryDecode(pub.Payload, [LongFast], b, n => n == a.NodeNum ? a.PublicKey : null)!;
        Assert.True(d.IsDecoded);
        Assert.True(d.IsPki);
        Assert.Equal("dm", d.Data!.Payload.ToStringUtf8());

        var other = MeshPacketCodec.TryDecode(pub.Payload, [LongFast], c, n => a.PublicKey)!;
        Assert.False(other.IsDecoded);
    }

    [Fact]
    public void NodeId_Format() => Assert.Equal("!0000abcd", MeshPacketCodec.FormatNodeId(0xABCD));
}
