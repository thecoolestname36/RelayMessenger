using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The links the address can hold (docs/direct-delivery-plan.md, Link and QR code, Opening): taken out so a reload never asks again, and a channel invite still works.</summary>
public class AddressLinksTests
{
    private const string Aes256 = "1PG7OiApB1nwvP+rz05pAQ1PG7OiApB1nwvP+rz05pA=";

    private static async Task<(MeshIdentity Who, string Url)> ContactUrlAsync()
    {
        var who = (await DirectPeer.StartAsync(new FakeRelay(), "Sam")).Me;
        return (who, ContactLink.ShareUrl("https://messenger.example.org/", who, new byte[ContactLink.TokenLength]));
    }

    [Fact]
    public async Task AContactLink_IsTakenOutOfTheAddress_SoAReloadDoesNotAskAgain()
    {
        var (_, url) = await ContactUrlAsync();

        var links = AddressLinks.Take(url);

        Assert.NotNull(links.Contact);
        Assert.Null(links.Channel);
        Assert.Equal("https://messenger.example.org/", links.Clean);
        Assert.False(AddressLinks.Take(links.Clean).Any);
    }

    [Fact]
    public async Task TheTakenContactLink_IsOneTheContactServiceReads()
    {
        var (who, url) = await ContactUrlAsync();

        var links = AddressLinks.Take(url);

        Assert.True(ContactLink.TryParse(links.Contact, out var contact, out _));
        Assert.Equal(who.NodeNum, contact!.Node);
        Assert.NotNull(contact.Token);
    }

    [Fact]
    public void AChannelInvite_IsStillTaken_AndNoContactIsSeen()
    {
        var invite = ChannelLink.ShareUrl("https://messenger.example.org/", new ChannelConfig("Trailhead", Aes256));

        var links = AddressLinks.Take(invite);

        Assert.NotNull(links.Channel);
        Assert.Null(links.Contact);
        Assert.Equal("https://messenger.example.org/", links.Clean);
    }

    [Fact]
    public async Task BothAtOnce_AreTaken_AndNeitherStaysInTheAddress()
    {
        var (_, contactUrl) = await ContactUrlAsync();
        var invite = ChannelLink.ShareUrl("https://messenger.example.org/", new ChannelConfig("Trailhead", Aes256));
        var both = invite + "&" + contactUrl[(contactUrl.IndexOf('#') + 1)..];

        var links = AddressLinks.Take(both);

        Assert.NotNull(links.Channel);
        Assert.NotNull(links.Contact);
        Assert.Equal("https://messenger.example.org/", links.Clean);
    }

    [Fact]
    public void AnAddressWithoutLinks_IsLeftAlone()
    {
        var links = AddressLinks.Take("https://messenger.example.org/#other=1");

        Assert.False(links.Any);
        Assert.Equal("https://messenger.example.org/#other=1", links.Clean);
    }
}
