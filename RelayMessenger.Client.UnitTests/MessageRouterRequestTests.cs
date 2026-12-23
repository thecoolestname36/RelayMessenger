using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// A first text from someone the user has no conversation with is a message request (docs/direct-delivery-plan.md, Client):
/// kept apart, answering nothing, until the user approves or denies it.
/// </summary>
public class MessageRouterRequestTests
{
    private readonly FakeRelay _relay = new();

    private Task<DirectPeer> PeerAsync(string name, string? key = null)
        => DirectPeer.StartAsync(_relay, name, key);

    /// <summary>A sender that sees <paramref name="to"/> on the web app (its DM is Direct), while <paramref name="to"/> has never heard of it.</summary>
    private async Task<(DirectPeer Stranger, DirectPeer Me)> StrangerAsync()
    {
        var stranger = await PeerAsync("Sam");
        var me = await PeerAsync("Mia");
        stranger.Know(me);
        return (stranger, me);
    }

    private static ConversationSummary Row(DirectPeer app, DirectPeer peer)
        => app.Conversations.GetConversations().Single(c => c.Key == ConversationKey.ForDirect(peer.Me.NodeNum));

    private static async Task SendAsync(DirectPeer from, DirectPeer to, string text)
    {
        var before = to.Thread(from).Count;
        await from.Router.SendDirectTextAsync(to.Me.NodeNum, text);
        await DirectPeer.UntilAsync(() => to.Thread(from).Count > before || to.Router.IsRequest(from.Me.NodeNum) && to.Thread(from).Count >= before);
    }

    [Fact]
    public async Task AFirstTextFromAStranger_IsOneUnreadRequest_AndNothingIsPublishedForIt()
    {
        var (sam, mia) = await StrangerAsync();

        await SendAsync(sam, mia, "hello");
        await DirectPeer.QuietAsync();

        var row = Row(mia, sam);
        Assert.Equal((true, 1), (mia.Conversations.IsRequest(sam.Me.NodeNum), row.UnreadCount));
        Assert.True(mia.Conversations.IsRequest(sam.Me.NodeNum));
        Assert.Equal(sam.Me.LongName, row.Title); // the name it carries stands in for a record
        Assert.Empty(mia.WebPublished);
        Assert.Empty(mia.MeshPublished);
        Assert.Null(mia.Nodes.GetPublicKey(sam.Me.NodeNum)); // nothing is recorded about them until approved
    }

    [Fact]
    public async Task MoreTextsFromTheSameStranger_JoinTheRequest_ButOnlyTheNewestTwentyStay()
    {
        var (sam, mia) = await StrangerAsync();

        for (var i = 0; i < 25; i++) await SendAsync(sam, mia, $"t{i}");

        var texts = mia.Thread(sam).Select(m => m.Text).ToList();
        Assert.Equal(20, texts.Count);
        Assert.Equal("t5", texts[0]);
        Assert.Equal("t24", texts[^1]);
        Assert.Single(mia.Conversations.GetConversations(), c => c.Key.DirectNode is { } n && mia.Conversations.IsRequest(n));
    }

    [Fact]
    public async Task TheCaps_WaitWhileStreaming_AndApplyWhenItEnds()
    {
        var (sam, mia) = await StrangerAsync();
        mia.Router.SetStreaming(true);

        for (var i = 0; i < 25; i++) await SendAsync(sam, mia, $"t{i}");
        Assert.Equal(25, mia.Thread(sam).Count);

        mia.Router.SetStreaming(false);
        Assert.Equal(20, mia.Thread(sam).Count);
    }

    [Fact]
    public async Task TheFiftyFirstRequest_TakesTheOldestOne_AndItsTextsGoWithIt()
    {
        var mia = await PeerAsync("Mia");
        var senders = new List<DirectPeer>();
        for (var i = 0; i < 51; i++)
        {
            var s = await PeerAsync($"S{i}");
            s.Know(mia);
            senders.Add(s);
            await SendAsync(s, mia, "hi");
        }

        var requests = mia.Conversations.GetConversations().Where(c => c.Key.DirectNode is { } n && mia.Conversations.IsRequest(n)).Select(c => c.Key).ToList();
        Assert.Equal(50, requests.Count);
        Assert.DoesNotContain(ConversationKey.ForDirect(senders[0].Me.NodeNum), requests);
        Assert.Empty(mia.Thread(senders[0]));
        Assert.False(mia.Router.IsRequest(senders[0].Me.NodeNum));
        Assert.Contains(ConversationKey.ForDirect(senders[50].Me.NodeNum), requests);
        // Not remembered as deleted: that list is bounded, and strangers could push out of it what the user deleted.
        Assert.Empty(mia.Archive.Tombstones.ToDto().UpTo);
        await mia.Conversations.DenyRequestAsync(senders[50].Me.NodeNum);
        Assert.Single(mia.Archive.Tombstones.ToDto().UpTo); // the user's own answer is
    }

    [Fact]
    public async Task Approving_RecordsTheKeyAndName_MakesTheDmDirect_AndSeesThemFromTheirFirstText()
    {
        var (sam, mia) = await StrangerAsync();
        await SendAsync(sam, mia, "one");
        await SendAsync(sam, mia, "two");
        var first = mia.Thread(sam)[0];

        await mia.Conversations.ApproveRequestAsync(sam.Me.NodeNum);

        Assert.False(mia.Conversations.IsRequest(sam.Me.NodeNum));
        Assert.Equal(sam.Me.PublicKey, mia.Nodes.GetPublicKey(sam.Me.NodeNum));
        Assert.Equal(sam.Me.LongName, mia.Nodes.GetUser(sam.Me.NodeNum)!.LongName);
        Assert.Equal(DeliveryMode.Direct, mia.Delivery.ModeOf(sam.Me.NodeNum));
        Assert.True(mia.Nodes.GetWebSinceMs(sam.Me.NodeNum) <= first.RelayMs);
        Assert.False(mia.Conversations.IsRequest(sam.Me.NodeNum));
        Assert.Equal(2, mia.Thread(sam).Count);
    }

    [Fact]
    public async Task ApprovingARequest_ConfirmsItsBroadcastTextsToo_OnWeb_OnceTheirWebAppIsSeen()
    {
        var sam = await PeerAsync("Sam");
        var mia = await PeerAsync("Mia");
        mia.Know(sam, seen: false);
        sam.Know(mia);
        await sam.Router.ChooseBroadcastAsync(ConversationKey.ForDirect(mia.Me.NodeNum));
        await sam.Router.SendDirectTextAsync(mia.Me.NodeNum, "on the air");
        await sam.Router.ChooseDirectAsync(ConversationKey.ForDirect(mia.Me.NodeNum));
        await sam.Router.SendDirectTextAsync(mia.Me.NodeNum, "by web");
        await DirectPeer.UntilAsync(() => mia.Thread(sam).Count == 2);
        Assert.True(mia.Router.IsRequest(sam.Me.NodeNum));
        await DirectPeer.QuietAsync();
        Assert.Empty(mia.WebPublished);
        Assert.Empty(mia.MeshPublished);

        await mia.Conversations.ApproveRequestAsync(sam.Me.NodeNum);

        await DirectPeer.UntilAsync(() => sam.Thread(mia).All(m => m.Receipt == Receipt.Delivered));
        Assert.Empty(mia.MeshPublished);
    }

    [Fact]
    public async Task Denying_DeletesTheRequest_AndTheNextTextIsANewOne()
    {
        var (sam, mia) = await StrangerAsync();
        await SendAsync(sam, mia, "spam");

        await mia.Conversations.DenyRequestAsync(sam.Me.NodeNum);

        Assert.False(mia.Router.IsRequest(sam.Me.NodeNum));
        Assert.Empty(mia.Thread(sam));
        Assert.DoesNotContain(mia.Conversations.GetConversations(), c => c.Key == ConversationKey.ForDirect(sam.Me.NodeNum));

        await SendAsync(sam, mia, "again");
        Assert.True(mia.Router.IsRequest(sam.Me.NodeNum));
        Assert.Single(mia.Thread(sam));
    }

    [Fact]
    public async Task NoRequest_WhenTheUserHasAConversationWithThem()
    {
        var (sam, mia) = await StrangerAsync();
        mia.OpenThread(sam);

        await SendAsync(sam, mia, "hello");

        Assert.False(mia.Router.IsRequest(sam.Me.NodeNum));
        Assert.False(mia.Conversations.IsRequest(sam.Me.NodeNum));
        Assert.Equal(sam.Me.PublicKey, mia.Nodes.GetPublicKey(sam.Me.NodeNum)); // recorded at once: a request records nothing, this does
    }

    [Fact]
    public async Task NoRequest_WhenTheUserWroteFirst()
    {
        var (sam, mia) = await StrangerAsync();
        mia.Know(sam, seen: false);
        await mia.Router.SendDirectTextAsync(sam.Me.NodeNum, "hi Sam");

        await SendAsync(sam, mia, "hello Mia");

        Assert.False(mia.Router.IsRequest(sam.Me.NodeNum));
    }

    [Fact]
    public async Task NoRequest_WhenTheTextCarriesTheCurrentLinkToken()
    {
        var (sam, mia) = await StrangerAsync();
        await sam.Router.OpenContactLinkAsync(await LinkOfAsync(mia, withToken: true));

        await SendAsync(sam, mia, "I opened your link");

        Assert.False(mia.Router.IsRequest(sam.Me.NodeNum));
        Assert.Equal(sam.Me.PublicKey, mia.Nodes.GetPublicKey(sam.Me.NodeNum));
    }

    [Fact]
    public async Task AnOldToken_AfterNewLink_MakesARequest()
    {
        var (sam, mia) = await StrangerAsync();
        await sam.Router.OpenContactLinkAsync(await LinkOfAsync(mia, withToken: true));
        await mia.Identity.NewContactTokenAsync();

        await SendAsync(sam, mia, "with the old link");

        Assert.True(mia.Router.IsRequest(sam.Me.NodeNum));
    }

    [Fact]
    public async Task TheToken_IsCarriedUntilATextComesBack()
    {
        var (sam, mia) = await StrangerAsync();
        await sam.Router.OpenContactLinkAsync(await LinkOfAsync(mia, withToken: true));
        mia.OpenThread(sam);

        await SendAsync(sam, mia, "one");
        await SendAsync(sam, mia, "two");
        Assert.NotNull(sam.Delivery.InviteFor(mia.Me.NodeNum));

        await SendAsync(mia, sam, "welcome");
        await DirectPeer.UntilAsync(() => sam.Delivery.InviteFor(mia.Me.NodeNum) is null);
    }

    [Fact]
    public async Task ARequest_SurvivesAReload_WithItsTexts()
    {
        var (sam, mia) = await StrangerAsync();
        await SendAsync(sam, mia, "kept");

        await mia.ReloadAsync();

        Assert.True(mia.Router.IsRequest(sam.Me.NodeNum));
        Assert.Equal("kept", Assert.Single(mia.Thread(sam)).Text);
        Assert.True(mia.Conversations.IsRequest(sam.Me.NodeNum));
    }

    [Fact]
    public async Task AReplyFromAnOwnDevice_EndsTheRequest()
    {
        var (sam, mia) = await StrangerAsync();
        await SendAsync(sam, mia, "hello");
        var mia2 = await PeerAsync("Mia2", Convert.ToBase64String(mia.Me.PrivateKey));
        mia2.Know(sam);

        await mia2.Router.SendDirectTextAsync(sam.Me.NodeNum, "hi, it is me"); // another device of the user answers

        await DirectPeer.UntilAsync(() => !mia.Router.IsRequest(sam.Me.NodeNum));
        Assert.Equal(2, mia.Thread(sam).Count);
        Assert.False(mia.Conversations.IsRequest(sam.Me.NodeNum));
    }

    [Fact]
    public async Task OpeningTheirContactLink_ApprovesTheirWaitingRequest_AndOnlyConfirmsItsText()
    {
        var (sam, mia) = await StrangerAsync();
        await SendAsync(sam, mia, "hello");

        var result = await mia.Router.OpenContactLinkAsync(await LinkOfAsync(sam, withToken: false));
        await DirectPeer.QuietAsync();

        Assert.Equal(ContactOutcome.Opened, result.Outcome);
        Assert.False(mia.Router.IsRequest(sam.Me.NodeNum));
        Assert.Equal(sam.Me.PublicKey, mia.Nodes.GetPublicKey(sam.Me.NodeNum));
        Assert.Single(mia.Thread(sam));
        Assert.Single(mia.Sent(WebTopic.Ack));
        Assert.Single(mia.WebPublished);
        Assert.Empty(mia.MeshPublished);
    }

    [Fact]
    public async Task TheFirstContact_ByLinkOrRequest_PublishesNothingByItself()
    {
        var (sam, mia) = await StrangerAsync();

        await mia.Router.OpenContactLinkAsync(await LinkOfAsync(sam, withToken: true));
        await DirectPeer.QuietAsync();

        Assert.Empty(mia.WebPublished);
        Assert.Empty(mia.MeshPublished);
    }

    [Fact]
    public async Task ALiveWebProvenPacketWeCannotDecrypt_StillShowsTheirWebApp()
    {
        var (sam, mia) = await StrangerAsync();
        mia.Know(sam, seen: false);
        Assert.Null(mia.Nodes.GetWebSinceMs(sam.Me.NodeNum));
        var other = MeshChannel.FromBase64("Elsewhere", "AQ==");
        var pub = MeshPacketCodec.BuildChannelPacket("US", sam.Me, other, MeshPacketCodec.TextData("x"), 0xFFFFFFFF);

        mia.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(pub.Topic, pub.Payload, DateTimeOffset.FromUnixTimeMilliseconds(_relay.Next()).UtcDateTime, false,
            sam.Me.PublicKey));
        await DirectPeer.UntilAsync(() => mia.Nodes.GetWebSinceMs(sam.Me.NodeNum) is not null);
    }

    [Fact]
    public async Task AnAckFromSomeoneWhoseLinkWasOpened_ShowsTheirWebApp_AfterAReload_WithNoMessageWrittenYet()
    {
        var (sam, mia) = await StrangerAsync();
        mia.Know(sam, seen: false); // their link was opened, but their web app is not yet seen
        await mia.Delivery.MarkLinkOpenedAsync(sam.Me.NodeNum, null);
        await mia.ReloadAsync();
        Assert.Null(mia.Nodes.GetWebSinceMs(sam.Me.NodeNum));

        var ack = mia.Seal(sam.Me, WebTopic.Ack, DirectTexts.Ack(5));
        mia.DeliverWeb(ack.Topic, ack.Payload);

        await DirectPeer.UntilAsync(() => mia.Nodes.GetWebSinceMs(sam.Me.NodeNum) is not null);
    }

    [Fact]
    public async Task AnAckFromSomeoneWeHaveNoConversationWith_CausesNothing()
    {
        var (sam, mia) = await StrangerAsync();
        mia.Know(sam, seen: false);
        var ack = mia.Seal(sam.Me, WebTopic.Ack, DirectTexts.Ack(5));

        mia.DeliverWeb(ack.Topic, ack.Payload);
        await DirectPeer.QuietAsync();

        Assert.Null(mia.Nodes.GetWebSinceMs(sam.Me.NodeNum));
        Assert.Empty(mia.WebPublished);
    }

    [Fact]
    public async Task TheInvite_IsTheLinksOwnTextForm_Base64UrlWithoutPadding()
    {
        var (sam, mia) = await StrangerAsync();
        var token = await mia.Identity.GetContactTokenAsync();
        await sam.Router.OpenContactLinkAsync(await LinkOfAsync(mia, withToken: true));

        await sam.Router.SendDirectTextAsync(mia.Me.NodeNum, "hi");

        var invite = WebMessage.ReadText(sam.Sent(WebTopic.Text).Single().Content)!.Invite!;
        Assert.Equal(token, LinkPayload.Decode(invite));
        Assert.DoesNotContain(invite, c => c is '+' or '/' or '=');
        await DirectPeer.UntilAsync(() => mia.Thread(sam).Count == 1);
        Assert.False(mia.Router.IsRequest(sam.Me.NodeNum)); // read back with the same decoder
    }

    [Fact]
    public async Task AContactLink_OpenedBeforeTheSavedNodesAreLoaded_MeetsTheKeyOnRecord()
    {
        var (sam, mia) = await StrangerAsync();
        mia.Nodes.RecordContact(sam.Me.NodeNum, new byte[32].Select((_, i) => (byte)(i + 1)).ToArray(), "Sam", "SAM", _relay.Next());
        await mia.ReloadAsync(start: false);

        var result = await mia.Router.OpenContactLinkAsync(await LinkOfAsync(sam, withToken: false));

        Assert.Equal(ContactOutcome.KeyDiffers, result.Outcome);
    }

    [Fact]
    public async Task ARequestStartsAtItsEarliestText_EvenWhenHistoryBringsItLast()
    {
        var (sam, mia) = await StrangerAsync();
        var t = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();
        foreach (var offset in new[] { 3000L, 2000L, 1000L }) // newest first, as history pages come
        {
            var m = mia.Seal(sam.Me, WebTopic.Text, DirectTexts.Text("t", sam.Me.LongName));
            await mia.ReplayWebAsync(m.Topic, m.Payload, DateTimeOffset.FromUnixTimeMilliseconds(t + offset).UtcDateTime);
        }

        Assert.Equal(t + 1000, mia.Delivery.WaitingSinceMs(sam.Me.NodeNum));
    }

    private static async Task<string> LinkOfAsync(DirectPeer owner, bool withToken)
    {
        var link = $"{ContactLink.Param}={ContactLink.Encode(owner.Me)}";
        if (withToken) link += $"&{ContactLink.TokenParam}={Convert.ToBase64String(await owner.Identity.GetContactTokenAsync()).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";
        return link;
    }
}
