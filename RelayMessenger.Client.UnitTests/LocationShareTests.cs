using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class LocationShareTests
{
    [Theory]
    [InlineData(0xffccee11u, "@!ffccee11 shared their location")]
    [InlineData(1u, "@!00000001 shared their location")]
    [InlineData(0xabcu, "@!00000abc shared their location")]
    public void TheShareText_NamesTheNodeWithEightLowerCaseDigits(uint id, string expected)
        => Assert.Equal(expected, LocationShare.Text(id));

    [Theory]
    [InlineData(0xffccee11u)]
    [InlineData(1u)]
    [InlineData(0xabcu)]
    public void TheShareText_IsAShareByItsOwnSender(uint id) => Assert.True(LocationShare.IsShareBy(LocationShare.Text(id), id));

    [Fact]
    public void UpperCaseHexOfTheSameId_IsAShare() => Assert.True(LocationShare.IsShareBy("@!FFCCEE11 shared their location", 0xffccee11u));

    [Theory]
    [InlineData("@!ffccee12 shared their location")]   // other id
    [InlineData("@!ffccee11 shared their location ")]   // trailing space
    [InlineData(" @!ffccee11 shared their location")]
    [InlineData("@!ffccee1 shared their location")]     // 7 digits
    [InlineData("@!ffccee110 shared their location")]   // 9 digits
    [InlineData("@!ffccee11  shared their location")]   // extra space
    [InlineData("hi @!ffccee11 shared their location")]
    [InlineData("@!ffccee11 shared their locations")]
    [InlineData("@!ffccee11 Shared their location")]
    [InlineData("!ffccee11 shared their location")]
    [InlineData("@!+fccee11 shared their location")]
    [InlineData("")]
    [InlineData(null)]
    public void NearMisses_AreNotAShare(string? text) => Assert.False(LocationShare.IsShareBy(text, 0xffccee11u));

    [Fact]
    public void ASharePassedOffAsAnotherNodes_IsNotAShare() => Assert.False(LocationShare.IsShareBy(LocationShare.Text(2), 3));

    [Fact]
    public void TheWords_DifferForOursAndSomeoneElses()
    {
        Assert.Equal("You shared your location", LocationShare.Words("Me", true));
        Assert.Equal("Ann shared their location", LocationShare.Words("Ann", false));
    }

    private static ChannelConfig Ch(int bits, bool broadcast = true, string psk = "AQ==")
        => new("Chat", psk, bits, BroadcastPosition: broadcast);

    [Fact]
    public void NoPositionChannel_GivesTheDefault() => Assert.Equal(13, LocationShare.ApproximateBits(null));

    [Fact]
    public void AChannelThatIsOff_GivesTheDefault() => Assert.Equal(13, LocationShare.ApproximateBits(Ch(16, broadcast: false)));

    [Theory]
    [InlineData(13)]
    [InlineData(16)]
    public void AnApproximateChannel_GivesItsOwnBits(int bits)
        => Assert.Equal(bits, LocationShare.ApproximateBits(Ch(bits, psk: Convert.ToBase64String(new byte[32]))));

    [Fact]
    public void APreciseChannel_NeverMakesTheShareReallyPrecise()
        => Assert.Equal(13, LocationShare.ApproximateBits(Ch(PositionPrecision.Precise, psk: Convert.ToBase64String(new byte[32]))));

    [Fact]
    public void APublicKeyChannel_GivesItsCappedBits()
        => Assert.Equal(15, LocationShare.ApproximateBits(Ch(18, psk: "AQ==")));

    [Fact]
    public void TheBubbleIsOneLine_WhereATapLeadsIsItsLabel()
    {
        Assert.Equal("You shared your location", LocationShare.Words("Ann", isOurs: true));
        Assert.Equal("Open your node", LocationShare.OpensHint("Ann", isOurs: true));
        Assert.Equal("Open Ann's node", LocationShare.OpensHint("Ann", isOurs: false));
        Assert.Equal("You shared your location. Open your node", LocationShare.OpensLabel("Ann", isOurs: true));
        Assert.Equal("Ann shared their location. Open Ann's node", LocationShare.OpensLabel("Ann", isOurs: false));
    }
}
