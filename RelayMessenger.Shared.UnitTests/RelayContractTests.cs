using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace RelayMessenger.Shared.UnitTests;

public class RelayIdentityProofTests
{
    private static (byte[] Priv, byte[] Pub) NewIdentity()
    {
        // The same raw 32-byte X25519 keys Meshtastic PKI uses.
        var gen = new X25519KeyPairGenerator();
        gen.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var pair = gen.GenerateKeyPair();
        return (((X25519PrivateKeyParameters)pair.Private).GetEncoded(), ((X25519PublicKeyParameters)pair.Public).GetEncoded());
    }

    [Fact]
    public void RightKey_Verifies()
    {
        var (priv, pub) = NewIdentity();
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var answer = RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Relay, priv, challenge, "client-1");
        Assert.NotNull(answer);
        Assert.True(RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.Relay, oneTime, pub, challenge, "client-1", answer));
    }

    [Fact]
    public void SomeoneElsesPublicKey_DoesNotVerify()
    {
        var (priv, _) = NewIdentity();
        var (_, victimPub) = NewIdentity();
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var answer = RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Relay, priv, challenge, "c")!;
        Assert.False(RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.Relay, oneTime, victimPub, challenge, "c", answer));
    }

    [Fact]
    public void Answer_IsBoundToClientIdAndChallenge()
    {
        var (priv, pub) = NewIdentity();
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var answer = RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Relay, priv, challenge, "a")!;
        Assert.False(RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.Relay, oneTime, pub, challenge, "b", answer));

        var (oneTime2, challenge2) = RelayIdentityProof.CreateChallenge();
        Assert.False(RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.Relay, oneTime2, pub, challenge2, "a", answer)); // replayed answer
    }

    /// <summary>
    /// A dishonest Relay Services asks the relay for a challenge in the user's name and gives it to the user's app as its own, with
    /// the client id it connected with as the challenge's id. The answer the app gives must not open the relay.
    /// </summary>
    [Fact]
    public void AnAnswerForOneServer_DoesNotLogInToTheOther()
    {
        var (priv, pub) = NewIdentity();
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        foreach (var (asked, used) in new[] { (RelayIdentityProof.LoginTo.Services, RelayIdentityProof.LoginTo.Relay), (RelayIdentityProof.LoginTo.Relay, RelayIdentityProof.LoginTo.Services) })
        {
            var answer = RelayIdentityProof.Answer(asked, priv, challenge, "web-0123456789abcdef")!;
            Assert.True(RelayIdentityProof.Verify(asked, oneTime, pub, challenge, "web-0123456789abcdef", answer));
            Assert.False(RelayIdentityProof.Verify(used, oneTime, pub, challenge, "web-0123456789abcdef", answer));
        }
    }

    [Fact]
    public void LowOrderKey_IsRejected()
    {
        var (oneTime, challenge) = RelayIdentityProof.CreateChallenge();
        var zeroKey = new byte[32];
        Assert.False(RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.Relay, oneTime, zeroKey, challenge, "c", new byte[32]));
        var badChallenge = new byte[RelayIdentityProof.ChallengeLength]; // one-time key all zeros
        Assert.Null(RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Relay, NewIdentity().Priv, badChallenge, "c"));
    }

    [Fact]
    public void Hello_IsThePublicKeyAlone()
    {
        var (_, pub) = NewIdentity();
        var hello = RelayIdentityProof.CreateHello(pub);
        Assert.True(RelayIdentityProof.TryParseHello(hello, out var key));
        Assert.Equal(pub, key);
        Assert.False(RelayIdentityProof.TryParseHello(hello.AsSpan(1), out _));
        Assert.False(RelayIdentityProof.TryParseHello([.. hello, 1, 2, 3, 4], out _)); // the old key ‖ node form
    }
}

public class MeshNodeNumberTests
{
    [Fact]
    public void Crc32_MatchesTheStandardCheckValue()
        => Assert.Equal(0xCBF43926u, MeshNodeNumber.Crc32("123456789"u8)); // CRC-32/ISO-HDLC check value, as zlib and the firmware

    [Fact]
    public void NodeNumber_IsTheCrc32OfThePublicKey()
    {
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        Assert.Equal(MeshNodeNumber.Crc32(key), MeshNodeNumber.FromPublicKey(key));
        Assert.Equal(0x87E6EC25u, MeshNodeNumber.Crc32(key)); // python3 zlib.crc32(bytes(range(1, 33)))
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(3u, false)]
    [InlineData(0xFFFFFFFFu, false)]
    [InlineData(4u, true)]
    [InlineData(0xa1b2c3d4u, true)]
    public void IsUsable_RejectsReservedNumbers(uint node, bool usable) => Assert.Equal(usable, MeshNodeNumber.IsUsable(node));
}

public class ConversationIdTests
{
    [Fact]
    public void Channel_RoundTrips()
    {
        var id = ConversationId.Channel("Long:Fast", 8);
        Assert.Equal("ch:8:Long:Fast", id.ToString());
        Assert.True(ConversationId.TryParse(id.ToString(), out var back));
        Assert.Equal(id, back);
    }

    [Fact]
    public void Direct_IsUnordered()
    {
        var a = ConversationId.Direct(0xa1b2c3d4, 0x11223344);
        var b = ConversationId.Direct(0x11223344, 0xa1b2c3d4);
        Assert.Equal(a, b);
        Assert.Equal("dm:11223344:a1b2c3d4", a.ToString());
        Assert.True(ConversationId.TryParse(a.ToString(), out var back));
        Assert.Equal(a, back);
        Assert.False(a.HasKeys);
        Assert.Null(a.NodeBucket);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ch:256:x")]
    [InlineData("ch:8:")]
    [InlineData("ch:-1:x")]
    [InlineData("dm:a1b2c3d4:11223344")] // not normalized
    [InlineData("dm:11223344:11223344")]
    [InlineData("dm:00000000:11223344")]
    [InlineData("dm:11223344:ffffffff")]
    [InlineData("dm:1122:a1b2c3d4")]
    [InlineData("xx:1:y")]
    public void Malformed_IsRejected(string? text) => Assert.False(ConversationId.TryParse(text, out _));
}
