using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.UnitTests;

public class IdentityTokenTests
{
    [Fact]
    public void ATokenCarriesTheKeyAndTheNode_UntilItExpires()
    {
        var clock = new TestClock();
        var tokens = new IdentityToken(clock);
        var who = new TestIdentity();
        var (token, expires) = tokens.Issue(who.Key, who.Node);
        Assert.Equal((clock.Now + ServicesLimits.TokenLifetime).ToUnixTimeMilliseconds(), expires);

        Assert.True(tokens.TryValidate(token, out var key, out var node));
        Assert.Equal((who.Key, who.Node), (key, node));
        clock.Now += ServicesLimits.TokenLifetime - TimeSpan.FromSeconds(1);
        Assert.True(tokens.TryValidate(token, out _, out _));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.False(tokens.TryValidate(token, out _, out _));
    }

    [Theory]
    [InlineData(0)]  // the key
    [InlineData(33)] // the node
    [InlineData(40)] // the expiry
    [InlineData(60)] // the MAC
    public void ATamperedToken_IsRefused(int index)
    {
        var tokens = new IdentityToken(new TestClock());
        var who = new TestIdentity();
        var raw = System.Buffers.Text.Base64Url.DecodeFromChars(tokens.Issue(who.Key, who.Node).Token);
        raw[index] ^= 1;
        Assert.False(tokens.TryValidate(System.Buffers.Text.Base64Url.EncodeToString(raw), out _, out _));
    }

    [Fact]
    public void ATokenOfAnotherStart_AndJunk_AreRefused()
    {
        var clock = new TestClock();
        var who = new TestIdentity();
        var token = new IdentityToken(clock).Issue(who.Key, who.Node).Token;
        var restarted = new IdentityToken(clock);
        foreach (var junk in new[] { token, null, "", "x", new string('A', 102), token + "A" }) Assert.False(restarted.TryValidate(junk, out _, out _));
    }
}
