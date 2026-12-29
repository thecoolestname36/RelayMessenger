using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class ContactShareTextTests
{
    [Fact]
    public async Task TheShareSheet_NamesTheUser()
    {
        var me = (await DirectPeer.StartAsync(new FakeRelay(), "Mia")).Me;
        var name = ContactShareText.NameOf(me);

        Assert.Equal("Mia", name);
        Assert.Equal("Mia on RelayMessenger", ContactShareText.ShareTitle(name));
        Assert.Equal("Write to Mia on RelayMessenger", ContactShareText.ShareBody(name));
    }

    [Fact]
    public void TheIntro_SaysNoRequestIsNeeded_AndTheFirstMessageIsDirect()
    {
        Assert.Equal("Whoever opens this link or scans this code can write to you without a request. The first message is Direct.", ContactShareText.Intro);
    }
}
