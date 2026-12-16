using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MessageLinksTests
{
    private static string[] Links(string text) => MessageLinks.Split(text).Where(s => s.Href is not null).Select(s => s.Text).ToArray();

    [Theory]
    [InlineData("see https://example.com/a?b=1&c=2#d now", "https://example.com/a?b=1&c=2#d")]
    [InlineData("HTTP://Example.com", "HTTP://Example.com")]
    [InlineData("https://example.com.", "https://example.com")]
    [InlineData("is it https://example.com/x?!", "https://example.com/x")]
    [InlineData("(see https://example.com/x)", "https://example.com/x")]
    [InlineData("https://en.wikipedia.org/wiki/Mesh_(network)", "https://en.wikipedia.org/wiki/Mesh_(network)")]
    [InlineData("http://192.168.1.1:8080/", "http://192.168.1.1:8080/")]
    [InlineData("a\nhttps://example.com\nb", "https://example.com")]
    public void Split_FindsTheAddress(string text, string link) => Assert.Equal([link], Links(text));

    [Theory]
    [InlineData("")]
    [InlineData("ok.so what, example.com")]
    [InlineData("javascript:alert(1) data:text/html,x file:///etc/passwd")]
    [InlineData("https:// alone, www.example.com")]
    [InlineData("xhttps://example.com")]
    public void Split_LeavesOtherTextPlain(string text) => Assert.Empty(Links(text));

    [Theory]
    [InlineData("a https://a.example, b http://b.example. c")]
    [InlineData("  https://a.example  \n\n")]
    [InlineData("https://a.example/‮gnp.exe")]
    public void Split_KeepsEveryCharacter(string text)
        => Assert.Equal(text, string.Concat(MessageLinks.Split(text).Select(s => s.Text)));

    [Fact]
    public void Split_EndsTheAddressAtAReadingOrderCharacter()
        => Assert.Equal(["https://a.example/"], Links("https://a.example/‮gnp.exe"));

    [Theory]
    [InlineData("see https://example.org/a", true)]
    [InlineData("HTTP://EXAMPLE.ORG", true)]
    [InlineData("no link at www.example.org, ratio 1:2 // done", false)]
    public void MayContain_PassesEveryTextSplitCouldLinkify(string text, bool may)
    {
        Assert.Equal(may, MessageLinks.MayContain(text));
        if (!may) Assert.DoesNotContain(MessageLinks.Split(text), s => s.Href is not null);
    }
}
