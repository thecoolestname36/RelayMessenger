using System.Security.Cryptography;
using System.Text;
using RelayMessenger.Shared;

namespace RelayMessenger.Shared.UnitTests;

public class PushProofTests
{
    private static readonly byte[] Psk = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
    private static readonly byte[] Challenge = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();

    [Fact]
    public void Compute_IsHmacSha256OfChallengeThenName()
    {
        byte[] data = [.. Challenge, .. Encoding.UTF8.GetBytes("Hiking")];
        var expected = HMACSHA256.HashData(Psk, data);
        Assert.Equal(expected, PushProof.Compute(Psk, Challenge, "Hiking"));
    }

    [Fact]
    public void Verify_AcceptsItsOwnProof() => Assert.True(PushProof.Verify(Psk, Challenge, "Hiking", PushProof.Compute(Psk, Challenge, "Hiking")));

    [Fact]
    public void Verify_RefusesAnotherPskChallengeNameOrProof()
    {
        var proof = PushProof.Compute(Psk, Challenge, "Hiking");
        var otherPsk = (byte[])Psk.Clone();
        otherPsk[0] ^= 1;
        var otherChallenge = (byte[])Challenge.Clone();
        otherChallenge[63] ^= 1;
        var tampered = (byte[])proof.Clone();
        tampered[0] ^= 1;

        Assert.False(PushProof.Verify(otherPsk, Challenge, "Hiking", proof));
        Assert.False(PushProof.Verify(Psk, otherChallenge, "Hiking", proof));
        Assert.False(PushProof.Verify(Psk, Challenge, "hiking", proof));
        Assert.False(PushProof.Verify(Psk, Challenge, "Hiking", tampered));
        Assert.False(PushProof.Verify(Psk, Challenge, "Hiking", proof.AsSpan(0, 31)));
    }

    [Fact]
    public void Verify_RefusesAnEmptyPsk() => Assert.False(PushProof.Verify([], Challenge, "Open", PushProof.Compute([], Challenge, "Open")));

    [Theory]
    [InlineData("abcdefghijklmnop", true)]
    [InlineData("ABC-def_0123456789", true)]
    [InlineData("abcdefghijklmno", false)]   // 15
    [InlineData("abcdefghijklmno=", false)]
    [InlineData("abcdefghijklmno+", false)]
    [InlineData("abcdefghijklmnoé", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidKey_IsSixteenToSixtyFourBase64UrlCharacters(string? key, bool valid) => Assert.Equal(valid, PushProof.IsValidKey(key));

    [Fact]
    public void IsValidKey_HasAnUpperLimit()
    {
        Assert.True(PushProof.IsValidKey(new string('a', 64)));
        Assert.False(PushProof.IsValidKey(new string('a', 65)));
    }
}
