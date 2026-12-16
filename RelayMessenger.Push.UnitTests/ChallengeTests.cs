using System.Buffers.Text;
using RelayMessenger.Shared;

namespace RelayMessenger.Push.UnitTests;

internal sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

public class ChallengeTests
{
    [Fact]
    public void Open_RecomputesTheKeyAndTheWholeChallenge_SoAnAnswerVerifies()
    {
        var challenges = new Challenges(new TestClock());
        var browser = new TestBrowser();
        var (id, challenge) = challenges.Create();
        Assert.Equal(RelayIdentityProof.ChallengeLength, challenge.Length);
        var answer = RelayIdentityProof.Answer(browser.PrivateKey, challenge, id)!;

        var opened = challenges.Open(id);
        Assert.NotNull(opened);
        Assert.Equal(challenge, opened.Value.Challenge);
        Assert.True(RelayIdentityProof.Verify(opened.Value.OneTimePrivateKey, browser.PublicKey, opened.Value.Challenge, id, answer));
    }

    [Fact]
    public void EveryChallengeIsNew()
    {
        var challenges = new Challenges(new TestClock());
        var (first, one) = challenges.Create();
        var (second, two) = challenges.Create();
        Assert.NotEqual(first, second);
        Assert.NotEqual(one[..32], two[..32]);
        Assert.NotEqual(one[32..], two[32..]);
    }

    [Fact]
    public void Open_RefusesAnExpiredId()
    {
        var clock = new TestClock();
        var challenges = new Challenges(clock);
        var (id, _) = challenges.Create();
        clock.Now += TimeSpan.FromSeconds(59);
        Assert.NotNull(challenges.Open(id));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.Null(challenges.Open(id));
    }

    [Theory]
    [InlineData(0)]  // the expiry
    [InlineData(8)]  // the random part
    [InlineData(39)] // the MAC
    public void Open_RefusesATamperedId(int index)
    {
        var challenges = new Challenges(new TestClock());
        var raw = Base64Url.DecodeFromChars(challenges.Create().Id);
        raw[index] ^= 1;
        Assert.Null(challenges.Open(Base64Url.EncodeToString(raw)));
    }

    [Fact]
    public void Open_RefusesAnIdOfAnotherStart_AndJunk()
    {
        var clock = new TestClock();
        var (id, _) = new Challenges(clock).Create();
        var restarted = new Challenges(clock);
        Assert.Null(restarted.Open(id));
        foreach (var junk in new[] { null, "", "x", new string('!', 54), new string(' ', 54), id + "A" }) Assert.Null(restarted.Open(junk));
    }
}
