using Google.Protobuf;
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
    [InlineData("hello @!1234abcd", true)]
    [InlineData("no link at www.example.org, ratio 1:2 // done", false)]
    public void MayContain_PassesEveryTextSplitCouldLinkify(string text, bool may)
    {
        Assert.Equal(may, MessageLinks.MayContain(text));
        if (!may) Assert.DoesNotContain(MessageLinks.Split(text), s => s.Href is not null);
    }

    // ---- Contact links in a message ----

    private static string ContactAddress(string token = "AAAAAAAAAAAAAAAAAAAAAA")
    {
        var key = RelayMessenger.Client.Services.Mesh.MeshCrypto.GenerateKeyPair().PublicKey;
        var contact = new Meshtastic.Protobufs.SharedContact
        {
            NodeNum = RelayMessenger.Shared.MeshNodeNumber.FromPublicKey(key),
            User = new Meshtastic.Protobufs.User { LongName = "Ada", ShortName = "ADA", PublicKey = Google.Protobuf.ByteString.CopyFrom(key) },
        };
        return $"https://host/#dm={Convert.ToBase64String(contact.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_')}&t={token}";
    }

    [Fact]
    public void AContactLinkInAMessage_IsOneLinkThatOpensInPlace()
    {
        var link = ContactAddress();
        Assert.Equal([link], Links($"write me: {link}."));
        Assert.Equal(LinkKind.Contact, MessageLinks.KindOf(link));
    }

    [Fact]
    public void ABrokenContactLink_IsStillAContactLink_SoTappingItSaysWhyItWasRefused()
    {
        Assert.Equal(LinkKind.Contact, MessageLinks.KindOf("https://host/#dm=not-a-contact&t=x"));
        Assert.True(MessageLinks.IsContactLink("dm=AAAA"));
    }

    [Theory]
    [InlineData("https://example.com/a?b=1#c")]
    [InlineData("https://host/#t=abc")]
    [InlineData("https://host/#channel=CgIIAQ")]
    public void OtherAddresses_AreNotContactLinks(string address)
        => Assert.NotEqual(LinkKind.Contact, MessageLinks.KindOf(address));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("CgIIAQ")]
    [InlineData("https://meshtastic.org/e/#CgIIAQ")]
    public void TextThatIsNoContactLink_IsLeftToTheChannelDialog(string pasted)
        => Assert.False(MessageLinks.IsContactLink(pasted));

    [Fact]
    public void Addresses_SayWhereEachLinkLies_AsSplitCutsThem()
    {
        const string text = "a https://one.example/x, then (https://two.example/y).";
        var found = MessageLinks.Addresses(text);
        Assert.Equal(["https://one.example/x", "https://two.example/y"], found.Select(r => text[r.Start..r.End]));
        Assert.Equal(MessageLinks.Split(text).Where(s => s.Href is not null).Select(s => s.Href), found.Select(r => text[r.Start..r.End]));
        Assert.Empty(MessageLinks.Addresses("no address here"));
    }
}
