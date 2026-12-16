using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class OpenLinkTests
{
    [Fact]
    public void ReadsTheConversationIdFromTheFragment_AndCleansTheAddress()
    {
        Assert.True(OpenLink.TryTake("http://localhost:5001/#open=c%3ALongFast", out var id, out var clean));
        Assert.Equal("c:LongFast", id);
        Assert.Equal("http://localhost:5001/", clean);
    }

    [Fact]
    public void ReadsAnEncodedNameWithASpace()
    {
        var uri = "https://relay.example/#open=" + Uri.EscapeDataString("c:Name with space");
        Assert.True(OpenLink.TryTake(uri, out var id, out var clean));
        Assert.Equal("c:Name with space", id);
        Assert.Equal("https://relay.example/", clean);
    }

    [Fact]
    public void ReadsADirectMessageId()
    {
        Assert.True(OpenLink.TryTake("https://relay.example/#open=d%3A123", out var id, out var clean));
        Assert.Equal("d:123", id);
        Assert.Equal("https://relay.example/", clean);
    }

    [Fact]
    public void AnUnencodedColonIsRead_AsTheWorkerOrAHandMadeLinkMayWriteIt()
    {
        Assert.True(OpenLink.TryTake("https://relay.example/#open=d:123", out var id, out _));
        Assert.Equal("d:123", id);
    }

    [Theory]
    [InlineData("https://relay.example/")]
    [InlineData("https://relay.example/#")]
    [InlineData("https://relay.example/#top")]
    [InlineData("https://relay.example/?open=c%3AX")]
    [InlineData("")]
    public void NoOpenFragment_TakesNothing_AndLeavesTheAddress(string uri)
    {
        Assert.False(OpenLink.TryTake(uri, out var id, out var clean));
        Assert.Equal(string.Empty, id);
        Assert.Equal(uri, clean);
    }

    [Theory]
    [InlineData("https://relay.example/#open=")]
    [InlineData("https://relay.example/#open")]
    public void AnEmptyValue_IsNotALink_AndTheAddressIsLeftAlone(string uri)
    {
        Assert.False(OpenLink.TryTake(uri, out var id, out var clean));
        Assert.Equal(string.Empty, id);
        Assert.Equal(uri, clean);
    }

    [Fact]
    public void ANullAddress_TakesNothing()
    {
        Assert.False(OpenLink.TryTake(null!, out var id, out var clean));
        Assert.Equal(string.Empty, id);
        Assert.Null(clean);
    }

    [Fact]
    public void AChannelInviteIsLeftAlone()
    {
        var uri = "https://relay.example/#channel=abc123";
        Assert.False(OpenLink.TryTake(uri, out var id, out var clean));
        Assert.Equal(string.Empty, id);
        Assert.Equal(uri, clean);
    }

    [Fact]
    public void OtherFragmentParametersAreKept()
    {
        Assert.True(OpenLink.TryTake("https://relay.example/#channel=abc&open=c%3AX&x=1", out var id, out var clean));
        Assert.Equal("c:X", id);
        Assert.Equal("https://relay.example/#channel=abc&x=1", clean);
    }

    [Fact]
    public void TheQueryStringIsKept()
    {
        Assert.True(OpenLink.TryTake("https://relay.example/app/?a=1&b=2#open=c%3AX", out var id, out var clean));
        Assert.Equal("c:X", id);
        Assert.Equal("https://relay.example/app/?a=1&b=2", clean);
    }

    [Fact]
    public void TheParameterNameIsCaseInsensitive()
    {
        Assert.True(OpenLink.TryTake("https://relay.example/#OPEN=c%3AX", out var id, out _));
        Assert.Equal("c:X", id);
    }
}

public class OpenLinkDirectTests
{
    [Theory]
    [InlineData("!00000001", "d:1")]
    [InlineData("!a1b2c3d4", "d:2712847316")]
    [InlineData("!FFFFFFFF", "d:4294967295")]
    public void DirectId_IsTheSendersThread(string from, string id) => Assert.Equal(id, OpenLink.DirectId(from));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("!")]
    [InlineData("a1b2c3d4")]
    [InlineData("!zzzz")]
    [InlineData("!123456789")]
    public void DirectId_IsNullForAnythingElse(string? from) => Assert.Null(OpenLink.DirectId(from));
}
