using System.Security.Cryptography;
using Meshtastic.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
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

    /// <summary>Copy of the original algorithm: a fresh BouncyCastle cipher per packet.</summary>
    private static byte[] ReferenceTransform(byte[] input, byte[] key, uint from, uint id)
    {
        var cipher = CipherUtilities.GetCipher("AES/CTR/NoPadding");
        cipher.Init(true, new ParametersWithIV(new KeyParameter(key), MeshCrypto.ChannelNonce(from, id)));
        return cipher.DoFinal(input);
    }

    private static readonly int[] Lengths = [0, 1, 15, 16, 17, 237];

    [Fact]
    public void TransformChannel_MatchesPerPacketReference_RandomKeysNoncesLengths()
    {
        foreach (var keyLen in new[] { 16, 32 })
        {
            var key = RandomNumberGenerator.GetBytes(keyLen);
            for (var i = 0; i < 20; i++)
                foreach (var len in Lengths)
                {
                    var data = RandomNumberGenerator.GetBytes(len);
                    var from = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
                    var id = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4));
                    Assert.Equal(ReferenceTransform(data, key, from, id), MeshCrypto.TransformChannel(data, key, from, id));
                }
        }
    }

    [Fact]
    public void TransformChannel_AlternatingKeys_MatchesReference()
    {
        var keys = new[] { RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(32) };
        for (var i = 0; i < 100; i++)
        {
            var key = keys[i % 2];
            var data = RandomNumberGenerator.GetBytes(Lengths[i % Lengths.Length]);
            uint from = (uint)(0x1000 + i), id = (uint)(7 + i * 31);
            Assert.Equal(ReferenceTransform(data, key, from, id), MeshCrypto.TransformChannel(data, key, from, id));
        }
    }

    [Fact]
    public void TransformChannel_MoreKeysThanCacheEntries_MatchesReference()
    {
        var keys = Enumerable.Range(0, 9).Select(i => RandomNumberGenerator.GetBytes(i % 2 == 0 ? 16 : 32)).ToArray();
        for (var round = 0; round < 3; round++)
            for (var k = 0; k < keys.Length; k++)
            {
                var data = RandomNumberGenerator.GetBytes(40 + k);
                uint id = (uint)(round * 100 + k + 1);
                Assert.Equal(ReferenceTransform(data, keys[k], 5, id), MeshCrypto.TransformChannel(data, keys[k], 5, id));
            }
    }

    [Fact]
    public void TransformChannel_ParallelThreadsWithMixedKeys_MatchReference()
    {
        var keys = new[] { RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(32), MeshCrypto.DefaultPsk };
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();

        var threads = Enumerable.Range(0, 8).Select(t => new Thread(() =>
        {
            var rnd = new Random(t);
            for (var i = 0; i < 500; i++)
            {
                var key = keys[rnd.Next(keys.Length)];
                var data = new byte[Lengths[rnd.Next(Lengths.Length)]];
                rnd.NextBytes(data);
                var from = (uint)rnd.Next();
                var id = (uint)rnd.Next();
                if (!ReferenceTransform(data, key, from, id).AsSpan().SequenceEqual(MeshCrypto.TransformChannel(data, key, from, id)))
                    failures.Add($"thread {t} iteration {i}");
            }
        })).ToArray();

        foreach (var th in threads) th.Start();
        foreach (var th in threads) th.Join();
        Assert.Empty(failures);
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
