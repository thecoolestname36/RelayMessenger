using Moq;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Shared;
using RelayMessenger.Client.Views;
using RelayMessenger.Client.Views.Settings;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The screens of docs/conversation-modes-plan.md §9: the one list, a thread's marks and lines, and the settings of a channel and a message.</summary>
public class ScreenViewsTests
{
    private readonly FakeRelay _relay = new();
    private readonly ViewHost _view = new();
    private const string OwnKey = "AAECAwQFBgcICQoLDA0ODw==";

    private static bool Has(string html, string testId) => html.Contains($"data-testid=\"{testId}\"");

    private static int Count(string html, string testId) => html.Split($"data-testid=\"{testId}\"").Length - 1;

    /// <summary>The card of one conversation in the list.</summary>
    private static string Card(string html, string title)
    {
        var at = html.IndexOf($">{title}</span>", StringComparison.Ordinal);
        Assert.True(at >= 0, title);
        return html[html.LastIndexOf("<li", at, StringComparison.Ordinal)..html.IndexOf("</li>", at, StringComparison.Ordinal)];
    }

    private Task<DirectPeer> StartAsync(bool needsApproval = false) => DirectPeer.StartAsync(_relay, "Ann", needsApproval: needsApproval);

    private static MeshIdentity Radio(DirectPeer a, string name = "Summit")
    {
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Nodes.UpdateUser(new MeshUser(radio.NodeNum, name, name[..3].ToUpperInvariant(), radio.PublicKey, "X", DateTime.UtcNow), channel: "LongFast");
        return radio;
    }

    /// <summary>Relay Services that answer: every approval asked about is <paramref name="state"/> of it.</summary>
    private void WithServices(Func<string, string, string> state, bool admin = false, ApprovalsOverview? overview = null)
    {
        _view.Services.IsAvailable = true;
        _view.Services.Access = admin ? ServicesAccess.Admin : ServicesAccess.Anonymous;
        _view.Services.Handle = (_, route, body) => route switch
        {
            ServicesRoutes.ApprovalStatus => (200, new ApprovalStatusResponse(((ApprovalStatusRequest)body!).Conversations
                .Select(c => new ApprovalStatus(c.Id, state(((ApprovalStatusRequest)body).What, c.Id))).ToArray()), null),
            ServicesRoutes.ApprovalsAdmin => (200, overview ?? new ApprovalsOverview([], []), null),
            _ => (0, null, null), // history and the rest give no answer
        };
    }

    private static string SideOf(DirectPeer a, string channel)
        => new ConversationIds(a.Channels, a.Identity, a.Nodes, new ChannelKeyring()).DirectSide(a.Channels.Find(channel)!)!.ToString();

    [Fact]
    public async Task ACard_MarksOnlyWhatIsOn()
    {
        var a = await StartAsync();
        await a.Channels.SaveAsync([.. a.Channels.Configs, new ChannelConfig("Kept", ""), new ChannelConfig("Loud", "")]);
        var (kept, loud) = (SideOf(a, "Kept"), SideOf(a, "Loud"));
        WithServices((what, id) => what == ApprovalKinds.History && id == kept ? ApprovalStates.Approved : ApprovalStates.None);
        _view.Notes.Setup(n => n.GetState(loud)).Returns(new ChatNotificationState(ChatNotificationAvailability.Enabled, true, ApprovalState.Approved));
        await a.Channels.SaveAsync([.. a.Channels.Configs, new ChannelConfig("Unasked", "")]);
        _view.Notes.Setup(n => n.GetState(SideOf(a, "Unasked"))).Returns(new ChatNotificationState(ChatNotificationAvailability.Enabled, true, ApprovalState.Approved, NeedsPermission: true));
        // Approved, but this user turned them off: no bell.
        _view.Notes.Setup(n => n.GetState(kept)).Returns(new ChatNotificationState(ChatNotificationAvailability.Enabled, false, ApprovalState.Approved));

        var html = await _view.RenderAsync<ConversationsView>(a);

        Assert.True(Has(Card(html, "Kept"), "conv-mark-history"));
        Assert.False(Has(Card(html, "Kept"), "conv-mark-bell"));
        Assert.True(Has(Card(html, "Loud"), "conv-mark-bell"));
        Assert.False(Has(Card(html, "Unasked"), "conv-mark-bell")); // nothing arrives before the browser was asked
        Assert.False(Has(Card(html, "Loud"), "conv-mark-history"));
        Assert.False(Has(Card(html, "LongFast"), "conv-mark-history"));
        Assert.False(Has(Card(html, "LongFast"), "conv-mark-bell"));
    }

    [Fact]
    public async Task ChannelsWithoutAMessage_StandAtTheEnd_ByName()
    {
        var a = await StartAsync();
        await a.Channels.SaveAsync([new ChannelConfig("Zulu", ""), .. a.Channels.Configs, new ChannelConfig("Bravo", ""), new ChannelConfig("alpha", "")]);
        var radio = Radio(a);
        await a.Router.SendTextAsync("first", "Zulu");
        a.Router.OpenThread(radio.NodeNum);
        await a.Router.SendTextAsync("second", "LongFast");

        Assert.Equal(["LongFast", "Zulu", "alpha", "Bravo", "Summit"], a.Conversations.GetConversations().Select(c => c.Title));
        var html = await _view.RenderAsync<ConversationsView>(a);
        Assert.Contains("5 conversations", html);
        Assert.DoesNotContain("conv-section", html); // one list, no sections
    }

    [Fact]
    public async Task ACard_SaysTheMode_AndItsTileWhatItIs()
    {
        var a = await StartAsync();
        await a.Channels.SaveAsync([.. a.Channels.Configs, new ChannelConfig("Trail", Convert.ToBase64String(new byte[32]))]);

        var html = await _view.RenderAsync<ConversationsView>(a);

        Assert.Contains("mode-broadcast", Card(html, "LongFast"));
        Assert.True(Has(Card(html, "LongFast"), "conv-tile-number"));
        Assert.Contains("chan-key-default", Card(html, "LongFast")); // anybody can read it
        Assert.Contains("mode-direct", Card(html, "Trail"));
        Assert.False(Has(Card(html, "Trail"), "conv-tile-number"));
        Assert.DoesNotContain("chan-key", Card(html, "Trail"));
    }

    [Fact]
    public async Task ATextOfOthers_IsMarkedWithTheWayItCame_AndARadiosInADirectChannel_AddsTheLine()
    {
        var a = await StartAsync();
        var b = await DirectPeer.StartAsync(_relay, "Bob");
        a.Know(b);
        await a.Channels.SetModeAsync("LongFast", DeliveryMode.Direct);
        await b.Router.SendTextAsync("from the web", "LongFast");
        await EverythingTheAppSends.SettledAsync(b);
        _view.Nav.OpenConversation(ConversationKey.ForChannel("LongFast"));

        var html = await _view.RenderAsync<ConversationsView>(a);

        Assert.Contains("data-testid=\"msg-mode\" data-mode=\"broadcast\"", html);
        Assert.False(Has(html, "conv-radios")); // Bob is on the web app: he gets what is sent Direct

        a.Nodes.RemoveNode(b.Me.NodeNum); // nobody was seen on the web app: a radio, as far as this device knows
        html = await _view.RenderAsync<ConversationsView>(a);
        Assert.Contains("Radios do not get what you write.", html);
        Assert.Contains(ChannelSendingText.Confirm, html); // a relay alone: the switch itself

        a.Mqtt.SetupGet(m => m.RelayUnknown).Returns(true); // before the first connection nobody knows whether an admin has to be asked
        html = await _view.RenderAsync<ConversationsView>(a);
        Assert.Contains("Radios do not get what you write.", html);
        Assert.False(Has(html, "conv-radios-ask"));
        a.Mqtt.SetupGet(m => m.RelayUnknown).Returns(false);

        // Under the header, over the messages; dismissed, it is gone, also after a reload.
        html = html[html.IndexOf("conv-header", StringComparison.Ordinal)..];
        Assert.InRange(html.IndexOf("data-testid=\"conv-radios\"", StringComparison.Ordinal), 0, html.IndexOf("conv-messages", StringComparison.Ordinal));
        Assert.True(Has(html, "conv-radios-dismiss"));
        await a.Channels.HideRadiosNoteAsync("LongFast");
        Assert.False(Has(await _view.RenderAsync<ConversationsView>(a), "conv-radios"));

        await a.Channels.SetModeAsync("LongFast", DeliveryMode.Broadcast);
        Assert.False(Has(await _view.RenderAsync<ConversationsView>(a), "conv-radios")); // they get it now
        await a.Channels.SetModeAsync("LongFast", DeliveryMode.Direct);
        Assert.True(Has(await _view.RenderAsync<ConversationsView>(a), "conv-radios")); // back on Direct it is news again
    }

    [Fact]
    public async Task ARequest_IsAnsweredBelowItsTexts_WhereTheTextFieldWillBe()
    {
        var a = await StartAsync();
        var stranger = MeshPacketCodecTests.NewIdentity();
        var text = a.Seal(stranger, WebTopic.Text, DirectTexts.Text("hello there"));
        a.DeliverWeb(text.Topic, text.Payload);
        await EverythingTheAppSends.SettledAsync(a);
        _view.Nav.OpenConversation(ConversationKey.ForDirect(stranger.NodeNum));

        var html = await _view.RenderAsync<ConversationsView>(a);

        html = html[html.IndexOf("conv-thread", StringComparison.Ordinal)..]; // the list beside it shows the text too
        int At(string part) => html.IndexOf(part, StringComparison.Ordinal);
        int[] order = [At("conv-header"), At("hello there"), At("data-testid=\"request-note\""), At("data-testid=\"request-deny\""), At("data-testid=\"request-approve\"")];
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        Assert.False(Has(html, "direct-settings-button")); // nothing to set before it is approved
        Assert.DoesNotContain("<textarea", html);
    }

    [Fact]
    public async Task SomebodyWhoWritesDirect_IsOnlineInTheNodeList()
    {
        var a = await StartAsync();
        var b = await DirectPeer.StartAsync(_relay, "Bob");
        await a.Channels.SetModeAsync("LongFast", DeliveryMode.Direct);
        await b.Channels.SetModeAsync("LongFast", DeliveryMode.Direct);
        await b.Router.SendTextAsync("from the web", "LongFast");
        await EverythingTheAppSends.SettledAsync(b);
        await EverythingTheAppSends.SettledAsync(a);

        var html = await _view.RenderAsync<NodesView>(a);

        Assert.Contains("Bob", html);
        Assert.Matches("<b[^>]*>1</b> online", html);
        Assert.DoesNotContain("never", html);
    }

    [Fact]
    public async Task ThePositionPicker_MarksThePrimaryChannel()
    {
        var a = await StartAsync();
        Assert.Contains("LongFast · Primary<", await _view.RenderAsync<PositionChannelPicker>(a));
    }

    [Fact]
    public async Task AnAdmin_SeesApproveWhereAUserSeesAsk()
    {
        var a = await StartAsync(needsApproval: true);
        var radio = Radio(a);
        var conversation = ConversationKey.ForDirect(radio.NodeNum);
        a.Approvals.Set(conversation, ApprovalState.None);
        a.Router.OpenThread(radio.NodeNum);
        _view.Nav.OpenConversation(conversation);
        WithServices((_, _) => ApprovalStates.None);

        var thread = await _view.RenderAsync<ConversationsView>(a);
        _view.Nav.OpenDirectSettings(radio.NodeNum);
        var settings = await _view.RenderAsync<DirectSettings>(a);
        Assert.Contains(">Ask the admin</button>", thread);
        Assert.Contains("Needs the admin's approval", settings);
        Assert.Contains("data-testid=\"direct-ask-admin\">Ask the admin<", settings);
        Assert.Contains("data-testid=\"history-ask\">Ask the admin<", settings);

        _view.Services.Access = ServicesAccess.Admin;
        _view.Nav.OpenConversation(conversation);
        thread = await _view.RenderAsync<ConversationsView>(a);
        _view.Nav.OpenDirectSettings(radio.NodeNum);
        settings = await _view.RenderAsync<DirectSettings>(a);
        Assert.Contains(">Approve</button>", thread);
        Assert.Contains("Your approval", settings);
        Assert.Contains("data-testid=\"direct-ask-admin\">Approve<", settings);
        Assert.Contains("data-testid=\"history-ask\">Approve<", settings);
        Assert.DoesNotContain("Ask the admin", settings);
    }

    [Fact]
    public async Task AnAdmin_AnswersInAChannelsSettings_WhatOthersAskedAndWhatWasApproved()
    {
        var a = await StartAsync(needsApproval: true);
        await a.Channels.SaveAsync([.. a.Channels.Configs, new ChannelConfig("Hikers", "")]);
        var side = SideOf(a, "Hikers");
        a.Approvals.Set("Hikers", ApprovalState.Pending);
        var asker = Convert.ToBase64String(TestIds.Identity(3).PublicKey);
        WithServices((what, _) => what == ApprovalKinds.History ? ApprovalStates.Approved : ApprovalStates.None, admin: true, new(
            [new PendingApproval(ApprovalKinds.Broadcast, [side], asker, "!00000001", "Mara", 5, false, Number: 2)],
            [new ApprovalDecision(ApprovalKinds.History, [side], true, "!00000002", 7, false)]));
        _view.Nav.OpenChannelEditor("Hikers");

        var html = await _view.RenderAsync<ChannelEditor>(a);

        Assert.Contains("Mara asked at", html);
        Assert.Contains("for number 2", html);
        Assert.Contains("data-testid=\"settings-approve\" data-what=\"broadcast\"", html);
        Assert.Contains("data-testid=\"settings-deny\" data-what=\"broadcast\"", html);
        Assert.Contains("data-testid=\"settings-take-back\" data-what=\"history\"", html);

        _view.Services.Access = ServicesAccess.Anonymous; // a user is given no list and no buttons
        html = await _view.RenderAsync<ChannelEditor>(a);
        Assert.False(Has(html, "settings-approve"));
        Assert.False(Has(html, "settings-take-back"));
        Assert.DoesNotContain("Mara asked at", html);
    }

    [Theory]
    [InlineData(ApprovalState.None, false, false)]
    [InlineData(ApprovalState.Approved, false, false)]
    [InlineData(ApprovalState.Pending, false, true)]
    [InlineData(ApprovalState.Denied, false, true)]
    [InlineData(ApprovalState.None, true, true)]
    public async Task ADirectChannel_ShowsTheBroadcastRow_WhileARequestWaitsOrWasDenied_AndToAnAdmin(ApprovalState state, bool admin, bool shown)
    {
        var a = await StartAsync(needsApproval: true);
        await a.Channels.SaveAsync([.. a.Channels.Configs, new ChannelConfig("Hikers", "")]);
        a.Approvals.Set("Hikers", state);
        WithServices((_, _) => ApprovalStates.None, admin);
        _view.Nav.OpenChannelEditor("Hikers");

        var html = await _view.RenderAsync<ChannelEditor>(a);

        Assert.Equal(shown, html.Contains(">Broadcast</span>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AChannelOnBroadcast_ShowsItsApproval_ToEverybody()
    {
        var a = await StartAsync(needsApproval: true);
        a.Approvals.Set("LongFast", ApprovalState.Approved, 0);
        WithServices((_, _) => ApprovalStates.None);
        _view.Nav.OpenChannelEditor("LongFast");

        var html = await _view.RenderAsync<ChannelEditor>(a);

        Assert.Contains(BroadcastApprovalText.ApprovedChannel, html);
        Assert.Contains("svc-pill ok", html);
    }

    [Fact]
    public async Task ASavedChannel_HasItsNameNumberKeyAndShare_AndThePositionUnderItsOwnHeading()
    {
        var a = await StartAsync();
        _view.Nav.OpenChannelEditor("LongFast");

        var html = await _view.RenderAsync<ChannelEditor>(a);

        foreach (var control in new[] { "channel-share", "channel-save", "channel-remove", "channel-name", "channel-number-value", "channel-key-show", "channel-send-direct", "channel-map-section" })
            Assert.True(Has(html, control), control);
        Assert.Contains("Position and map", html);
        Assert.False(Has(html, "approval-section")); // no Relay Services, nothing to approve
    }

    /// <summary>The note is about the live position: a channel that only answers requests sends nothing Direct.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task TheNoteAboutADirectChannel_StandsOnlyWhereTheLivePositionIsOn(bool live, bool noted)
    {
        var a = await StartAsync();
        await a.Channels.SaveAsync([.. a.Channels.Configs, new ChannelConfig("Trail", "", PositionRequests: true)]);
        await a.Channels.SetBroadcastAsync(live ? "Trail" : null);
        _view.Nav.OpenChannelEditor("Trail");

        Assert.Equal(noted, Has(await _view.RenderAsync<ChannelEditor>(a), "position-sends-direct"));
    }

    [Fact]
    public async Task APinSharedInAMessage_IsALineInItsThread_WhereItsTimeIs()
    {
        var a = await StartAsync();
        var b = await DirectPeer.StartAsync(_relay, "Bob");
        a.Know(b);
        a.OpenThread(b);
        var bob = ConversationKey.ForDirect(b.Me.NodeNum);
        _view.Nav.OpenConversation(bob);
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "before the pin");
        await Task.Delay(5); // a later millisecond
        await a.Router.SendWaypointAsync(new WaypointDraft(0, 47, 8, "Camp", "", 0, false, null, [bob]));
        await Task.Delay(5);
        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "after the pin");
        await EverythingTheAppSends.SettledAsync(a);

        var html = await _view.RenderAsync<ConversationsView>(a);

        Assert.Equal(1, Count(html, "conv-pin"));
        // Newest first in the markup.
        var (after, pin, before) = (html.IndexOf("after the pin", StringComparison.Ordinal), html.IndexOf("data-testid=\"conv-pin\"", StringComparison.Ordinal), html.LastIndexOf("before the pin", StringComparison.Ordinal));
        Assert.True(after < pin && pin < before, $"{after} {pin} {before}");
    }

    [Theory]
    [InlineData(ApprovalState.None, "Ask the admin", true)]
    [InlineData(ApprovalState.Pending, "Send on Broadcast", false)]
    public async Task ChoosingBroadcast_AsksTheAdminOnce(ApprovalState approval, string confirm, bool number)
    {
        var a = await StartAsync(needsApproval: true);
        a.Approvals.Set("LongFast", approval, 0);
        var html = await _view.RenderAsync<BroadcastDialog>(a, new() { ["Channel"] = a.Channels.Find("LongFast") });

        Assert.Contains($">{confirm}</button>", html);
        Assert.Equal(number, Has(html, "channel-number-0"));
        Assert.Equal(!number, html.Contains(ChannelSendingText.AlreadyAsked));
    }

    [Fact]
    public async Task PositionRequests_ShowOnlyWhereTheUserSendsOnBroadcast()
    {
        var a = await StartAsync();
        await a.Channels.SaveAsync([.. a.Channels.Configs, new ChannelConfig("Ridge", ""), new ChannelConfig("Mesh", "", Number: 1, Mode: DeliveryMode.Broadcast)]);

        _view.Nav.OpenChannelEditor("Ridge");
        var direct = await _view.RenderAsync<ChannelEditor>(a);
        _view.Nav.OpenChannelEditor("Mesh");
        var onAir = await _view.RenderAsync<ChannelEditor>(a);

        Assert.False(Has(direct, "position-requests"));
        Assert.Contains("With this channel's members, by itself", direct);
        Assert.True(Has(onAir, "position-requests"));
        Assert.Contains("With its members and radios, by itself", onAir);
    }

    [Fact]
    public async Task JoiningWithALink_AsksNothing_AlsoWithATakenNumber()
    {
        var a = await StartAsync();
        await a.Channels.SaveAsync([.. a.Channels.Configs, new ChannelConfig("Ridge", "", Number: 2)]);
        var link = ChannelLink.ShareUrl("https://host/", new ChannelConfig("Hike", "", Number: 2));
        _view.Invites.Offer(link);

        var html = await _view.RenderAsync<ChannelJoinDialog>(a);

        Assert.DoesNotContain("app-modal", html);
        Assert.Equal((2, DeliveryMode.Direct), (a.Channels.Find("Hike")!.Number, a.Channels.Find("Hike")!.Mode));
        Assert.Equal(2, a.Channels.Find("Ridge")!.Number);
        Assert.Equal(ConversationKey.ForChannel("Hike"), _view.Nav.OpenThread);
        Assert.Null(_view.Invites.Pending);
    }

    [Fact]
    public async Task JoiningWithALinkThatAsksForAPosition_OffersASwitch_AndSharesNothing()
    {
        var a = await StartAsync();
        var link = ChannelLink.ShareUrl("https://host/", new ChannelConfig("Hike", OwnKey, 16, BroadcastPosition: true));
        _view.Invites.Offer(link);

        var html = await _view.RenderAsync<ChannelJoinDialog>(a);

        Assert.True(Has(html, "join-location") && !Has(html, "join-notify"));
        Assert.Contains("You joined Hike", html);
        Assert.Contains("Members see your position to", html);
        Assert.DoesNotContain(" checked", html);
        Assert.False(a.Channels.Find("Hike")!.SharesPosition);
        Assert.False(a.Channels.Find("Hike")!.PositionRequests);
    }

    [Fact]
    public async Task ANameThatIsHereWithAnotherKey_AsksFirst_AndChangesNothingMeanwhile()
    {
        var a = await StartAsync();
        await a.Channels.SaveAsync([.. a.Channels.Configs, new ChannelConfig("Hike", "")]);
        _view.Invites.Offer(ChannelLink.ShareUrl("https://host/", new ChannelConfig("Hike", OwnKey)));

        var html = await _view.RenderAsync<ChannelJoinDialog>(a);

        Assert.True(Has(html, "invite-other-key") && Has(html, "invite-replace") && Has(html, "invite-cancel"));
        Assert.Equal("", a.Channels.Find("Hike")!.Psk);
        Assert.Null(_view.Nav.OpenThread);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALinkThatProposesNotifications_TurnsNothingOn_AndOffersASwitch(bool proposes)
    {
        var a = await StartAsync();
        WithServices((_, _) => ApprovalStates.None);
        _view.Notes.Setup(n => n.UpdateStateAsync(It.IsAny<string>())).ReturnsAsync(true);
        _view.Notes.Setup(n => n.GetState(It.IsAny<string>())).Returns(new ChatNotificationState(ChatNotificationAvailability.NeedsApproval, false, ApprovalState.None));
        _view.Invites.Offer(ChannelLink.ShareUrl("https://host/", new ChannelConfig("Hike", "", Notify: proposes)));

        var html = await _view.RenderAsync<ChannelJoinDialog>(a);

        Assert.False(a.Channels.Find("Hike")!.Notify);
        Assert.Equal(proposes, Has(html, "join-notify"));
        Assert.Equal(proposes, html.Contains("An admin has to approve them first."));
        Assert.DoesNotContain(" checked", html);
        _view.Notes.Verify(n => n.RequestPermissionAsync(), Times.Never);
        _view.Notes.Verify(n => n.AskAdminAsync(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhoHasTheDefaultName_IsAskedForOneAfterJoining_WhateverTheLinkProposes(bool proposes)
    {
        var a = await StartAsync();
        var link = ChannelLink.ShareUrl("https://host/", new ChannelConfig("Hike", OwnKey, 32, BroadcastPosition: proposes));
        await a.Identity.UpdateNamesAsync("Relay 63da", "63da");
        _view.Invites.Offer(link);
        var html = await _view.RenderAsync<ChannelJoinDialog>(a);
        Assert.True(Has(html, "join-name") && html.Contains("You joined Hike"));
        Assert.Equal(proposes, Has(html, "join-location") && html.Contains(ChannelInviteText.Proposes));

        // A link for a channel that is here already joins nothing, and asks nothing.
        _view.Invites.Offer(link);
        Assert.DoesNotContain("app-modal", await _view.RenderAsync<ChannelJoinDialog>(a));
    }

    [Fact]
    public async Task WhoHasANameOfTheirOwn_IsNotAskedForOne()
    {
        var a = await StartAsync();
        _view.Invites.Offer(ChannelLink.ShareUrl("https://host/", new ChannelConfig("Hike", OwnKey, 32, BroadcastPosition: true)));
        Assert.False(Has(await _view.RenderAsync<ChannelJoinDialog>(a), "join-name"));
    }

    [Fact]
    public async Task ALinkThatProposesNotifications_WithNoAnswerFromTheServer_OffersNothing()
    {
        var a = await StartAsync();
        WithServices((_, _) => ApprovalStates.None);
        _view.Invites.Offer(ChannelLink.ShareUrl("https://host/", new ChannelConfig("Hike", "", Notify: true)));
        Assert.DoesNotContain("app-modal", await _view.RenderAsync<ChannelJoinDialog>(a));
        Assert.NotNull(a.Channels.Find("Hike"));
    }

    [Fact]
    public async Task ANewChannel_IsANameAndAKey_OrALink_AndOpensWithItsShareDialog()
    {
        var a = await StartAsync();
        _view.Nav.OpenChannelEditor(null);

        var html = await _view.RenderAsync<ChannelEditor>(a);

        foreach (var control in new[] { "channel-name", "channel-key", "channel-key-new", "channel-key-default", "channel-key-none", "channel-join-link", "channel-save" })
            Assert.True(Has(html, control), control);
        Assert.False(Has(html, "channel-map-section"));
        Assert.False(Has(html, "channel-send-direct"));

        var made = ConversationKey.ForChannel("LongFast");
        _view.Nav.OpenAddedChannel(made);
        html = await _view.RenderAsync<ConversationsView>(a);
        Assert.Contains("Share \"LongFast\"", html);
        Assert.False(_view.Nav.TakeShare(made)); // once
    }

    [Fact]
    public async Task AMessageWithARadio_HasNoDirect_SaysThatItDoesNotNotify_AndThatItShowsAsNotDelivered()
    {
        var a = await StartAsync(needsApproval: true);
        var radio = Radio(a);
        var conversation = ConversationKey.ForDirect(radio.NodeNum);
        a.Approvals.Set(conversation, ApprovalState.None);
        a.Router.OpenThread(radio.NodeNum);
        WithServices((_, _) => ApprovalStates.None);
        _view.Nav.OpenDirectSettings(radio.NodeNum);

        var html = await _view.RenderAsync<DirectSettings>(a);

        var at = html.IndexOf("data-testid=\"direct-send-direct\"", StringComparison.Ordinal);
        Assert.Contains("disabled", html[html.LastIndexOf('<', at)..html.IndexOf('>', at)]);
        Assert.True(Has(html, "notify-radio"));
        Assert.False(Has(html, "notify-action"));
        Assert.Contains("shows them as not delivered", html);
    }

    [Fact]
    public void TheDialogsOfATakeBack_SayForWhom_AndThatHistoryIsDeleted()
    {
        var history = ApprovalText.TakeBackQuestion(ApprovalKinds.History, "Hikers", message: false);
        Assert.Equal(("Turn off history for Hikers?", "Turn off and delete"), (history.Title, history.Action));
        Assert.Contains("all its members", history.Body);
        var broadcast = ApprovalText.TakeBackQuestion(ApprovalKinds.Broadcast, "Ann", message: true);
        Assert.Equal("Take back", broadcast.Action);
        Assert.Contains("both of you", broadcast.Body);
    }
}
