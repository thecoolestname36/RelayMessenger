using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Opening a contact link (docs/direct-delivery-plan.md, Client): the DM's thread opens, or the link is refused with a sentence.</summary>
public class ContactInvitesTests
{
    private readonly FakeRelay _relay = new();

    private async Task<(DirectPeer Me, DirectPeer Other, ContactInvites Invites, AppNavigationState Nav)> SetUpAsync()
    {
        var me = await DirectPeer.StartAsync(_relay, "Mia");
        var other = await DirectPeer.StartAsync(_relay, "Sam");
        var nav = new AppNavigationState();
        return (me, other, new ContactInvites(me.Router, me.Conversations, nav, me.Nodes), nav);
    }

    private static string LinkOf(MeshIdentity who) => $"{ContactLink.Param}={ContactLink.Encode(who)}";

    [Fact]
    public async Task ALink_OpensTheThread_AndTheConversation()
    {
        var (me, other, invites, nav) = await SetUpAsync();
        var key = ConversationKey.ForDirect(other.Me.NodeNum);

        Assert.True(await invites.OpenAsync(LinkOf(other.Me)));

        Assert.Null(invites.Error);
        Assert.Equal(key, nav.OpenThread);
        Assert.Contains(me.Conversations.GetConversations(), c => c.Key == key);
        Assert.Empty(me.WebPublished);
        Assert.Empty(me.MeshPublished);
    }

    [Fact]
    public async Task OwnLink_DoesNothing_AndIsNoError()
    {
        var (me, _, invites, nav) = await SetUpAsync();

        Assert.True(await invites.OpenAsync(LinkOf(me.Me)));

        Assert.Null(invites.Error);
        Assert.Null(nav.OpenThread);
        Assert.DoesNotContain(me.Conversations.GetConversations(), c => c.Key.DirectNode is not null);
    }

    [Fact]
    public async Task NotALink_SetsTheSentence_UntilDismissed()
    {
        var (me, _, invites, nav) = await SetUpAsync();
        var changes = 0;
        invites.OnChanged += () => changes++;

        Assert.False(await invites.OpenAsync("https://example.org/page"));
        Assert.Equal(ContactInviteText.NotAContactLink, invites.Error);
        Assert.Null(nav.OpenThread);
        Assert.Empty(me.WebPublished);

        invites.Dismiss();
        Assert.Null(invites.Error);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task ADamagedLink_SetsTheDamagedSentence()
    {
        var (_, _, invites, _) = await SetUpAsync();

        Assert.False(await invites.OpenAsync("dm=AAAA"));

        Assert.Equal(ContactInviteText.Damaged, invites.Error);
    }

    [Fact]
    public async Task ANodeNumberThatIsNotTheKeys_SetsTheWrongNodeSentence()
    {
        var (_, other, invites, _) = await SetUpAsync();
        var shared = new SharedContact
        {
            NodeNum = other.Me.NodeNum ^ 0x00FFFF00,
            User = new User { Id = other.Me.UserId, LongName = "X", ShortName = "X", PublicKey = ByteString.CopyFrom(other.Me.PublicKey) },
        };
        var link = $"{ContactLink.Param}={Convert.ToBase64String(shared.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";

        Assert.False(await invites.OpenAsync(link));

        Assert.Equal(ContactInviteText.WrongNode, invites.Error);
    }

    [Fact]
    public async Task ALinkWithAnotherKeyThanTheOneOnRecord_NamesThePerson_AndOpensNothing()
    {
        var (me, other, invites, nav) = await SetUpAsync();
        me.Nodes.RecordContact(other.Me.NodeNum, new byte[32].Select((_, i) => (byte)(i + 1)).ToArray(), "Sam", "SAM", _relay.Next());

        Assert.False(await invites.OpenAsync(LinkOf(other.Me)));

        Assert.Equal(ContactInviteText.KeyDiffers("Sam"), invites.Error);
        Assert.Null(nav.OpenThread);
    }
}
