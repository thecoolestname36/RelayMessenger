using System.Buffers.Text;
using RelayMessenger.Server.Services.Common.Challenges;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>From the push POC's <c>ChallengeTests</c>.</summary>
public class IdentityChallengeTests
{
    [Fact]
    public void Open_RecomputesTheKeyAndTheWholeChallenge_SoAnAnswerVerifies()
    {
        var challenges = new IdentityChallenges(new TestClock());
        var who = new TestIdentity();
        var made = challenges.Create();
        var challenge = Convert.FromBase64String(made.Challenge);
        Assert.Equal(RelayIdentityProof.ChallengeLength, challenge.Length);
        var answer = RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Services, who.PrivateKey, challenge, made.Id)!;

        var opened = challenges.Open(made.Id);
        Assert.NotNull(opened);
        Assert.Equal(challenge, opened.Challenge);
        Assert.True(RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.Services, opened.OneTimePrivateKey, who.PublicKey, opened.Challenge, made.Id, answer));
    }

    [Fact]
    public void EveryChallengeIsNew()
    {
        var challenges = new IdentityChallenges(new TestClock());
        var first = challenges.Create();
        var second = challenges.Create();
        Assert.NotEqual(first.Id, second.Id);
        var one = Convert.FromBase64String(first.Challenge);
        var two = Convert.FromBase64String(second.Challenge);
        Assert.NotEqual(one[..32], two[..32]);
        Assert.NotEqual(one[32..], two[32..]);
    }

    [Fact]
    public void Open_RefusesAnExpiredId()
    {
        var clock = new TestClock();
        var challenges = new IdentityChallenges(clock);
        var made = challenges.Create();
        clock.Now += TimeSpan.FromSeconds(59);
        Assert.NotNull(challenges.Open(made.Id));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.Null(challenges.Open(made.Id));
    }

    [Theory]
    [InlineData(0)]  // the expiry
    [InlineData(8)]  // the random part
    [InlineData(39)] // the MAC
    public void Open_RefusesATamperedId(int index)
    {
        var challenges = new IdentityChallenges(new TestClock());
        var raw = Base64Url.DecodeFromChars(challenges.Create().Id);
        raw[index] ^= 1;
        Assert.Null(challenges.Open(Base64Url.EncodeToString(raw)));
    }

    [Fact]
    public void Open_RefusesAnIdOfAnotherStart_AndJunk()
    {
        var clock = new TestClock();
        var id = new IdentityChallenges(clock).Create().Id;
        var restarted = new IdentityChallenges(clock);
        Assert.Null(restarted.Open(id));
        foreach (var junk in new[] { null, "", "x", new string('!', 54), new string(' ', 54), id + "A" }) Assert.Null(restarted.Open(junk));
    }
}
