using Meshtastic.Crypto;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MeshCryptoTests
{
    [Fact]
    public void ExpandPsk_AQ_IsDefaultKey()
        => Assert.Equal(MeshCrypto.DefaultPsk, MeshCrypto.ExpandPsk("AQ=="));

    [Fact]
    public void ExpandPsk_SingleByte2_BumpsLastByte()
    {
        var key = MeshCrypto.ExpandPsk(new byte[] { 2 });
        Assert.Equal((byte)(MeshCrypto.DefaultPsk[^1] + 1), key[^1]);
        Assert.Equal(MeshCrypto.DefaultPsk[..^1], key[..^1]);
    }

    [Fact]
    public void ExpandPsk_EmptyAndZero_AreNoEncryption()
    {
        Assert.Empty(MeshCrypto.ExpandPsk(""));
        Assert.Empty(MeshCrypto.ExpandPsk(new byte[] { 0 }));
    }

    [Fact]
    public void ChannelHash_LongFastDefault_Is8()
        => Assert.Equal((byte)8, MeshCrypto.ChannelHash("LongFast", MeshCrypto.DefaultPsk));

    [Fact]
    public void TransformChannel_RoundTrips()
    {
        var plain = "hello mesh"u8.ToArray();
        var enc = MeshCrypto.TransformChannel(plain, MeshCrypto.DefaultPsk, 0x1234, 99);
        Assert.NotEqual(plain, enc);
        Assert.Equal(plain, MeshCrypto.TransformChannel(enc, MeshCrypto.DefaultPsk, 0x1234, 99));
    }

    [Fact]
    public void TransformChannel_MatchesMeshtasticLibrary()
    {
        var plain = "interop check"u8.ToArray();
        var key = MeshCrypto.DefaultPsk;
        var expected = PacketEncryption.TransformPacket(plain, MeshCrypto.ChannelNonce(0xABCD, 4242), key);
        Assert.Equal(expected, MeshCrypto.TransformChannel(plain, key, 0xABCD, 4242));
    }

    [Fact]
    public void Pki_RoundTrips_AndTamperingFails()
    {
        var (aPriv, aPub) = MeshCrypto.GenerateKeyPair();
        var (bPriv, bPub) = MeshCrypto.GenerateKeyPair();
        var plain = "secret"u8.ToArray();

        var enc = MeshCrypto.EncryptPki(aPriv, bPub, plain, 77, 0xA);
        Assert.Equal(plain, MeshCrypto.DecryptPki(bPriv, aPub, enc, 77, 0xA));

        enc[0] ^= 0xFF;
        Assert.Null(MeshCrypto.DecryptPki(bPriv, aPub, enc, 77, 0xA));
    }
}
