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
    public void ATextWithNothingInIt_IsTakenForTheWrongKey_AndNotShown()
    {
        // AES-CTR has no check: another group's packet (the same channel name and hash, another key) can decrypt to this.
        var me = NewIdentity();
        var empty = MeshPacketCodec.BuildChannelPacket("US", me, LongFast, MeshPacketCodec.TextData(""));
        Assert.False(MeshPacketCodec.TryDecode(empty.Payload, [LongFast])!.IsDecoded);
        var text = MeshPacketCodec.BuildChannelPacket("US", me, LongFast, MeshPacketCodec.TextData("hi"));
        Assert.True(MeshPacketCodec.TryDecode(text.Payload, [LongFast])!.IsDecoded);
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

    // Firmware: CryptoEngine::encryptPacket does nothing when key.length == 0, so a keyless channel's "encrypted" field holds
    // the Data bytes as they are; the hash is xorHash(name) (Channels::generateHash, empty key). A radio with MQTT
    // encryption_enabled ignores a decoded packet (MQTT.cpp onReceive "Ignore decoded msg on MQTT, encryption enabled").
    [Fact]
    public void KeylessChannel_SendsTheEncryptedFormWithTheNameHash()
    {
        var me = NewIdentity();
        var open = MeshChannel.FromBase64("Open", "");
        var pub = MeshPacketCodec.BuildChannelPacket("US", me, open, MeshPacketCodec.TextData("plain"));

        Assert.Equal(MeshPacket.PayloadVariantOneofCase.Encrypted, pub.Packet.PayloadVariantCase);
        Assert.Equal((byte)"Open".Aggregate(0, (h, c) => h ^ c), pub.Packet.Channel);
        Assert.Equal(open.Hash, pub.Packet.Channel);
        var data = Data.Parser.ParseFrom(pub.Packet.Encrypted.ToByteArray()); // the bytes are not transformed
        Assert.Equal("plain", data.Payload.ToStringUtf8());
        Assert.True(MeshPacketCodec.TryDecode(pub.Payload, [open])!.IsDecoded);
        // AA== is keyless too
        Assert.Empty(MeshChannel.FromBase64("Open", "AA==").Key);
    }

    // Two channels with one key and one hash read the same packets. Over the air nothing tells them apart; what comes from the relay names its channel.
    [Theory]
    [InlineData("AQ==", "FastLong")] // the same letters, so the same hash
    [InlineData("", "FastLong")]
    public void OfTwoChannelsThatReadAPacket_ItIsTheOneItNames_WhateverTheirOrder(string psk, string name)
    {
        var (first, second) = (MeshChannel.FromBase64("LongFast", psk), MeshChannel.FromBase64(name, psk));
        Assert.Equal(first.Hash, second.Hash);
        foreach (var channel in new[] { first, second })
        {
            var sent = MeshPacketCodec.BuildChannelPacket("US", NewIdentity(), channel, MeshPacketCodec.TextData("hi"));
            Assert.Equal(channel.Name, MeshPacketCodec.TryDecode(sent.Payload, [first, second])!.ChannelName);
            Assert.Equal(channel.Name, MeshPacketCodec.TryDecode(sent.Payload, [second, first])!.ChannelName);
            // A name we do not hold (a gateway calls the channel something else): any that reads it, as before.
            var other = Envelope(sent.Topic, sent.Packet, "Elsewhere", sent.Packet.From);
            Assert.Equal(first.Name, MeshPacketCodec.TryDecode(other.Payload, [first, second])!.ChannelName);
        }
    }

    // Firmware Router.cpp perhapsDecode: a channel whose key length is 0 "decrypts" by parsing the bytes as they are, found by
    // the hash in MeshPacket.channel (the same hash generateHash gives).
    [Fact]
    public void KeylessChannel_ReadsARadiosEncryptedForm()
    {
        var open = MeshChannel.FromBase64("Open", "");
        var data = MeshPacketCodec.TextData("from a radio");
        var packet = new MeshPacket { From = 5, To = MeshPacketCodec.BroadcastAddress, Id = 42, HopLimit = 3, HopStart = 3, Channel = open.Hash,
            Encrypted = data.ToByteString() };
        var env = Envelope(MeshPacketCodec.EnvelopeTopic("US", "Open", 5), packet, "Open", 5);

        var d = MeshPacketCodec.TryDecode(env.Payload, [LongFast, open])!;
        Assert.True(d.IsDecoded);
        Assert.Equal("Open", d.ChannelName);
        Assert.Equal("from a radio", d.Data!.Payload.ToStringUtf8());
        // a channel held with a key does not read it, and a packet addressed to someone is never a text
        Assert.False(MeshPacketCodec.TryDecode(env.Payload, [LongFast])!.IsDecoded);
        var dm = new MeshPacket(packet) { To = 9 };
        Assert.False(MeshPacketCodec.TryDecode(Envelope(env.Topic, dm, "Open", 5).Payload, [open])!.IsDecoded);
    }

    // Firmware MQTT.cpp onReceive: a decoded packet is accepted by channel name (channels.getByName(e.channel_id)) and gets
    // p->channel = ch.index, the slot, not the hash. So match the envelope's channel_id, only on a channel held without a key.
    [Fact]
    public void KeylessChannel_ReadsDecodedByChannelName_NeverIntoAnEncryptedChannel()
    {
        var open = MeshChannel.FromBase64("Open", "");
        // a gateway uploads the slot index (1), which is not the hash
        byte Slot(MeshChannel c) => (byte)(c.Hash == 1 ? 2 : 1);
        MeshPublish Decoded(string channelId, byte slot) => Envelope(MeshPacketCodec.EnvelopeTopic("US", channelId, 5),
            new MeshPacket { From = 5, To = MeshPacketCodec.BroadcastAddress, Id = 7, HopLimit = 3, HopStart = 3, Channel = slot,
                Decoded = MeshPacketCodec.TextData("decoded") }, channelId, 5);

        var read = MeshPacketCodec.TryDecode(Decoded("Open", Slot(open)).Payload, [LongFast, open])!;
        Assert.True(read.IsDecoded);
        Assert.Equal("Open", read.ChannelName);

        // the gateway's decoded copy of an encrypted channel (slot 0..7) is never read into it, whatever the slot
        for (byte slot = 0; slot < 8; slot++)
            Assert.False(MeshPacketCodec.TryDecode(Decoded("LongFast", slot).Payload, [LongFast, open])!.IsDecoded);
        // nor into a keyless channel whose hash happens to equal the slot, when the name differs
        Assert.False(MeshPacketCodec.TryDecode(Decoded("Elsewhere", open.Hash).Payload, [LongFast, open])!.IsDecoded);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APkiPacket_AsksForAnAcknowledgment_OnlyWhenToldTo(bool wantAck)
    {
        var a = NewIdentity();
        var b = NewIdentity();
        var pub = MeshPacketCodec.BuildPkiPacket("US", a, b.NodeNum, b.PublicKey, MeshPacketCodec.TextData("dm"), wantAck: wantAck);
        Assert.Equal(wantAck, pub.Packet.WantAck);
        Assert.Equal(wantAck, ServiceEnvelope.Parser.ParseFrom(pub.Payload).Packet.WantAck);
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
