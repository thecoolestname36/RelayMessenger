using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class AppNavigationStateTests
{
    [Fact]
    public void ShowOnMap_OpensTheMap_HandsTheTargetOverOnce_AndBackReturnsToTheDetails()
    {
        var nav = new AppNavigationState();
        nav.OpenNode(42);
        var details = nav.Snapshot();
        var target = new MapTarget(42, "LongFast");

        nav.ShowOnMap(target);

        Assert.Equal(AppView.Map, nav.CurrentView);
        Assert.Equal(target, nav.TakeMapTarget());
        Assert.Null(nav.TakeMapTarget()); // a later visit to the Map tab leaves the map where it is
        nav.Restore(details);
        Assert.Equal(AppView.Nodes, nav.CurrentView);
        Assert.Equal(42u, nav.SelectedNode);
    }

    [Fact]
    public void SettingsGroups_AllStartCollapsed()
    {
        var nav = new AppNavigationState();

        foreach (var g in Enum.GetValues<SettingsGroup>())
            Assert.False(nav.IsSettingsGroupOpen(g));
    }

    [Fact]
    public void TappingTheActiveSettingsTab_CollapsesEveryGroup_ButSwitchingTabsKeepsThem()
    {
        var nav = new AppNavigationState();
        nav.SelectTab(AppView.Settings);
        nav.ToggleSettingsGroup(SettingsGroup.Position);
        nav.ToggleSettingsGroup(SettingsGroup.NodeDatabase);

        nav.SelectTab(AppView.Map);
        nav.SelectTab(AppView.Settings); // coming back keeps what was open
        Assert.True(nav.IsSettingsGroupOpen(SettingsGroup.Position));

        var changed = 0;
        nav.OnChanged += () => changed++;
        nav.SelectTab(AppView.Settings); // the active tab again: the default view
        Assert.False(nav.IsSettingsGroupOpen(SettingsGroup.Position));
        Assert.False(nav.IsSettingsGroupOpen(SettingsGroup.NodeDatabase));
        Assert.Equal(1, changed);

        nav.SelectTab(AppView.Settings); // already the default view: nothing to do
        Assert.Equal(1, changed);
    }

    [Fact]
    public void TappingTheActiveConnectionTab_CollapsesOnlyItsGroups()
    {
        var nav = new AppNavigationState();
        nav.ToggleSettingsGroup(SettingsGroup.Position);
        nav.SelectTab(AppView.Connection);
        nav.ToggleSettingsGroup(SettingsGroup.RadioSetup);
        nav.ToggleSettingsGroup(SettingsGroup.Approvals);

        nav.SelectTab(AppView.Map);
        nav.SelectTab(AppView.Connection); // coming back keeps what was open
        Assert.True(nav.IsSettingsGroupOpen(SettingsGroup.RadioSetup));

        var changed = 0;
        nav.OnChanged += () => changed++;
        nav.SelectTab(AppView.Connection); // the active tab again: every Connection group collapses
        Assert.False(nav.IsSettingsGroupOpen(SettingsGroup.RadioSetup));
        Assert.False(nav.IsSettingsGroupOpen(SettingsGroup.Approvals));
        Assert.True(nav.IsSettingsGroupOpen(SettingsGroup.Position)); // Settings' groups are not Connection's
        Assert.Equal(1, changed);

        nav.SelectTab(AppView.Connection);
        Assert.Equal(1, changed);

        nav.ToggleSettingsGroup(SettingsGroup.History);
        nav.SelectTab(AppView.Settings);
        nav.SelectTab(AppView.Settings); // and tapping the active Settings tab leaves Connection's alone
        Assert.False(nav.IsSettingsGroupOpen(SettingsGroup.Position));
        Assert.True(nav.IsSettingsGroupOpen(SettingsGroup.History));
    }

    [Theory]
    [InlineData(SettingsGroup.User, AppView.Settings)]
    [InlineData(SettingsGroup.NodeDatabase, AppView.Settings)]
    [InlineData(SettingsGroup.ConnectionDetails, AppView.Connection)]
    [InlineData(SettingsGroup.ServicesConnection, AppView.Connection)]
    [InlineData(SettingsGroup.Approvals, AppView.Connection)]
    public void EachGroup_BelongsToOneTab(SettingsGroup group, AppView tab) => Assert.Equal(tab, SettingsGroups.TabOf(group));

    [Fact]
    public void TheHeaderProfileButton_OpensSettingsWithJustThatGroupExpanded()
    {
        var nav = new AppNavigationState();
        nav.OpenSettingsGroup(SettingsGroup.User);

        Assert.Equal(AppView.Settings, nav.CurrentView);
        Assert.True(nav.IsSettingsGroupOpen(SettingsGroup.User));
        Assert.False(nav.IsSettingsGroupOpen(SettingsGroup.Security));
    }

    [Fact]
    public void ToggleSettingsGroup_FlipsOnlyThatGroup_AndSurvivesTabSwitches()
    {
        var nav = new AppNavigationState();

        nav.ToggleSettingsGroup(SettingsGroup.Position);
        nav.ToggleSettingsGroup(SettingsGroup.User);
        nav.ToggleSettingsGroup(SettingsGroup.User); // opened, then closed again
        nav.Navigate(AppView.Map);
        nav.Navigate(AppView.Settings);

        Assert.True(nav.IsSettingsGroupOpen(SettingsGroup.Position));
        Assert.False(nav.IsSettingsGroupOpen(SettingsGroup.User));
    }

    [Fact]
    public void ChannelList_OpensUnderSettings_AndBackReturnsToSettingsRoot()
    {
        var nav = new AppNavigationState();

        nav.OpenChannelList();
        Assert.Equal(AppView.Settings, nav.CurrentView);
        Assert.Equal(SettingsPage.Channels, nav.SettingsPage);

        nav.CloseSettingsPage();
        Assert.Equal(SettingsPage.Root, nav.SettingsPage);
        Assert.Equal(AppView.Settings, nav.CurrentView);
    }

    [Fact]
    public void EditorOpenedFromList_BacksToList_ThenSettings()
    {
        var nav = new AppNavigationState();
        nav.OpenChannelList();

        nav.OpenChannelEditor("Hike");
        Assert.Equal(SettingsPage.Channel, nav.SettingsPage);
        Assert.Equal("Hike", nav.EditingChannel);

        nav.CloseSettingsPage();
        Assert.Equal(SettingsPage.Channels, nav.SettingsPage);
        Assert.Null(nav.EditingChannel);
    }

    [Fact]
    public void EditorOpenedFromConversations_BacksToConversations_KeepingTheOpenThread()
    {
        var nav = new AppNavigationState();
        var thread = ConversationKey.ForChannel("LongFast");
        nav.OpenConversation(thread);

        nav.OpenChannelEditor(null); // new channel
        Assert.Equal(AppView.Settings, nav.CurrentView);
        Assert.Null(nav.EditingChannel);

        nav.CloseSettingsPage();
        Assert.Equal(AppView.Conversations, nav.CurrentView);
        Assert.Equal(SettingsPage.Root, nav.SettingsPage);
        Assert.Equal(thread, nav.OpenThread);
    }

    [Fact]
    public void DirectSettings_OpenFromAThread_BackReturnsToTheThreadsTab_KeepingTheThread()
    {
        var nav = new AppNavigationState();
        var thread = ConversationKey.ForDirect(0xABCD);
        nav.OpenConversation(thread);

        nav.OpenDirectSettings(0xABCD);
        Assert.Equal((AppView.Settings, SettingsPage.Direct, (uint?)0xABCD, (AppView?)AppView.Conversations), (nav.CurrentView, nav.SettingsPage, nav.EditingDirect, nav.SettingsReturnTo));
        Assert.Null(nav.EditingChannel);

        nav.CloseSettingsPage();
        Assert.Equal((AppView.Conversations, SettingsPage.Root, (uint?)null, (AppView?)null), (nav.CurrentView, nav.SettingsPage, nav.EditingDirect, nav.SettingsReturnTo));
        Assert.Equal(thread, nav.OpenThread);
    }

    [Fact]
    public void DirectSettings_OpenedFromTheDockedChatOnTheMapTab_BackReturnsToTheMap()
    {
        var nav = new AppNavigationState();
        nav.SetMapChatDocked(true);
        nav.Navigate(AppView.Map);
        nav.OpenConversationHere(ConversationKey.ForDirect(7));

        nav.OpenDirectSettings(7);
        Assert.Equal((AppView?)AppView.Map, nav.SettingsReturnTo);

        nav.CloseSettingsPage();
        Assert.Equal((AppView.Map, ConversationKey.ForDirect(7)), (nav.CurrentView, nav.OpenThread));
    }

    [Fact]
    public void DirectSettings_AreLeftByTheActiveSettingsTab_AndDoNotLeakIntoTheChannelEditor()
    {
        var nav = new AppNavigationState();
        nav.OpenDirectSettings(9);

        nav.SelectTab(AppView.Settings);
        Assert.Equal((SettingsPage.Root, (uint?)null, (AppView?)null), (nav.SettingsPage, nav.EditingDirect, nav.SettingsReturnTo));

        nav.OpenDirectSettings(9);
        nav.Navigate(AppView.Conversations);
        nav.OpenChannelEditor("LongFast");
        Assert.Equal((SettingsPage.Channel, (uint?)null), (nav.SettingsPage, nav.EditingDirect));
    }

    [Fact]
    public void LeavingSettings_KeepsTheChannelRoute()
    {
        var nav = new AppNavigationState();
        nav.OpenChannelList();
        nav.OpenChannelEditor("LongFast");

        nav.Navigate(AppView.Map);
        nav.Navigate(AppView.Settings);

        Assert.Equal((SettingsPage.Channel, "LongFast"), (nav.SettingsPage, nav.EditingChannel));
    }

    [Fact]
    public void CloseRemovedChannel_ClosesItsPage_AndOnlyItsOwnThread_InOneChange()
    {
        var nav = new AppNavigationState();
        foreach (var (removed, stays) in new[] { ("Other", true), ("Hike", false) })
        {
            nav.OpenConversation(ConversationKey.ForChannel("Hike"));
            nav.OpenChannelEditor(removed);
            var changes = 0;
            void Count() => changes++;
            nav.OnChanged += Count;

            nav.CloseRemovedChannel(removed);

            nav.OnChanged -= Count;
            Assert.Equal((AppView.Conversations, SettingsPage.Root), (nav.CurrentView, nav.SettingsPage));
            Assert.Equal(stays, nav.OpenThread is not null);
            Assert.Equal(1, changes);
        }
    }

    [Fact]
    public void OpenSettingsGroup_ShowsSettingsExpandedAndRequestsFocusOnce()
    {
        var nav = new AppNavigationState();
        nav.OpenChannelList(); // a sub-page is open; the shortcut returns to the accordion page
        nav.Navigate(AppView.Map);

        nav.OpenSettingsGroup(SettingsGroup.Position);

        Assert.Equal(AppView.Settings, nav.CurrentView);
        Assert.Equal(SettingsPage.Root, nav.SettingsPage);
        Assert.True(nav.IsSettingsGroupOpen(SettingsGroup.Position));
        Assert.False(nav.ConsumeSettingsFocus(SettingsGroup.User));
        Assert.True(nav.ConsumeSettingsFocus(SettingsGroup.Position));
        Assert.False(nav.ConsumeSettingsFocus(SettingsGroup.Position));
    }

    [Fact]
    public void OpenSettingsGroup_ReopensUserAfterItWasCollapsed()
    {
        var nav = new AppNavigationState();
        nav.ToggleSettingsGroup(SettingsGroup.User); // collapse

        nav.OpenSettingsGroup(SettingsGroup.User);

        Assert.True(nav.IsSettingsGroupOpen(SettingsGroup.User));
    }

    [Fact]
    public void OpenNode_SelectsIt_OnTheNodesTab_AndSurvivesTabSwitches()
    {
        var nav = new AppNavigationState();
        var changes = 0;
        nav.OnChanged += () => changes++;

        nav.OpenNode(0x1234);
        nav.Navigate(AppView.Map);
        nav.Navigate(AppView.Nodes);

        Assert.Equal(0x1234u, nav.SelectedNode);
        Assert.Equal(AppView.Nodes, nav.CurrentView);
        Assert.True(changes >= 1);
    }

    [Theory]
    [InlineData(AppView.Conversations)]
    [InlineData(AppView.Map)] // the chat docked on the map
    public void OpenNodeFromThread_ClosesBackToTheThread_AndTheNodeTheNodesTabHad(AppView view)
    {
        var nav = new AppNavigationState();
        var thread = ConversationKey.ForChannel("LongFast");
        nav.OpenNode(7);
        nav.Navigate(view);
        nav.OpenConversationHere(thread);
        var before = nav.Snapshot();

        nav.OpenNodeFromThread(0x1234);
        Assert.Equal((AppView.Nodes, (uint?)0x1234), (nav.CurrentView, nav.SelectedNode));
        Assert.Equal(thread, nav.OpenThread);

        nav.CloseNode();
        Assert.Equal(before, nav.Snapshot());
    }

    [Fact]
    public void ANodeOpenedFromALocationShare_OpensAtItsPosition_Once_AndOnlyThatNode()
    {
        var nav = new AppNavigationState();
        nav.Navigate(AppView.Conversations);

        nav.OpenNodeFromThread(0x1234, atPosition: true);
        Assert.False(nav.TakeOpenAtPosition(0x9999)); // another node's details: not this one's wish, and it is spent
        nav.OpenNodeFromThread(0x1234, atPosition: true);
        Assert.True(nav.TakeOpenAtPosition(0x1234));
        Assert.False(nav.TakeOpenAtPosition(0x1234)); // once: a later render does not scroll again

        nav.CloseNode();
        nav.OpenNodeFromThread(0x1234); // the sender line or a mention: the top of the details
        Assert.False(nav.TakeOpenAtPosition(0x1234));
    }

    [Fact]
    public void AfterANodeFromAThread_TheListAndTheTabLeadToTheListAgain()
    {
        var nav = new AppNavigationState();
        nav.OpenNodeFromThread(1);
        nav.OpenNode(2); // picked in the list beside it
        nav.CloseNode();
        Assert.Equal((AppView.Nodes, (uint?)null), (nav.CurrentView, nav.SelectedNode));

        nav.Navigate(AppView.Conversations);
        nav.OpenNodeFromThread(1);
        nav.SelectTab(AppView.Nodes); // the active tab: its base screen
        Assert.Equal((AppView.Nodes, (uint?)null, (NodeReturn?)null), (nav.CurrentView, nav.SelectedNode, nav.NodeReturnTo));
    }

    [Fact]
    public void CloseNode_ReturnsToTheList_AndIsANoOpWhenNothingIsOpen()
    {
        var nav = new AppNavigationState();
        var changes = 0;
        nav.OnChanged += () => changes++;

        nav.CloseNode();
        Assert.Equal(0, changes);

        nav.OpenNode(7);
        nav.CloseNode();
        Assert.Null(nav.SelectedNode);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void SelectTab_OnTheCurrentTab_GoesBackToItsRoot()
    {
        var nav = new AppNavigationState();
        nav.OpenConversation(ConversationKey.ForChannel("LongFast"));
        var changes = 0;
        nav.OnChanged += () => changes++;

        nav.SelectTab(AppView.Conversations); // already on Conversations, in a thread

        Assert.Null(nav.OpenThread);
        Assert.Equal(AppView.Conversations, nav.CurrentView);
        Assert.Equal(1, changes);
        nav.SelectTab(AppView.Conversations); // already at the root: nothing to do
        Assert.Equal(1, changes);
    }

    [Fact]
    public void SelectTab_OnTheActiveNodesTab_ClosesTheDetails()
    {
        var nav = new AppNavigationState();
        nav.OpenNode(0x1234);

        nav.SelectTab(AppView.Nodes);

        Assert.Equal((AppView.Nodes, (uint?)null), (nav.CurrentView, nav.SelectedNode));
    }

    [Fact]
    public void SelectTab_OnTheActiveSettingsTab_ResetsToTheMainPage()
    {
        var nav = new AppNavigationState();
        nav.OpenChannelList();
        nav.OpenChannelEditor("LongFast");
        var changes = 0;
        nav.OnChanged += () => changes++;

        nav.SelectTab(AppView.Settings);

        Assert.Equal((AppView.Settings, SettingsPage.Root, (string?)null, (AppView?)null), (nav.CurrentView, nav.SettingsPage, nav.EditingChannel, nav.SettingsReturnTo));
        Assert.Equal(1, changes);
        nav.SelectTab(AppView.Settings); // already at the root
        Assert.Equal(1, changes);
    }

    [Fact]
    public void SelectTab_OnAnotherTab_KeepsThatTabsSubState()
    {
        var nav = new AppNavigationState();
        var thread = ConversationKey.ForChannel("LongFast");
        nav.OpenNode(0x1234);
        nav.OpenConversation(thread);

        nav.SelectTab(AppView.Nodes);
        Assert.Equal((AppView.Nodes, (uint?)0x1234, thread), (nav.CurrentView, nav.SelectedNode, nav.OpenThread));

        nav.SelectTab(AppView.Conversations);
        Assert.Equal((AppView.Conversations, (uint?)0x1234, thread), (nav.CurrentView, nav.SelectedNode, nav.OpenThread));
    }

    [Fact]
    public void SelectTab_AwayFromAndBackToSettings_KeepsItsPage()
    {
        var nav = new AppNavigationState();
        nav.OpenChannelList();
        nav.OpenChannelEditor("Camp");

        nav.SelectTab(AppView.Map);
        nav.SelectTab(AppView.Settings);

        Assert.Equal((AppView.Settings, SettingsPage.Channel, "Camp"), (nav.CurrentView, nav.SettingsPage, nav.EditingChannel));
    }

    [Fact]
    public void SelectTab_ToADifferentTab_RaisesOneChange_AndNoneForAnActiveRootTab()
    {
        var nav = new AppNavigationState();
        var changes = 0;
        nav.OnChanged += () => changes++;

        nav.SelectTab(AppView.Map);
        Assert.Equal(1, changes);
        nav.SelectTab(AppView.Map); // active, nothing to reset
        Assert.Equal(1, changes);
    }

    [Fact]
    public void CrossLinkAndBack_ThenTappingTheOriginalTab_KeepsItsSubState()
    {
        var nav = new AppNavigationState();
        var thread = ConversationKey.ForChannel("LongFast");
        nav.OpenConversation(thread);
        var origin = nav.Snapshot();
        nav.OpenNode(7);            // a cross-link to node details
        nav.Restore(origin);        // browser Back
        nav.SelectTab(AppView.Nodes);
        nav.SelectTab(AppView.Conversations);

        Assert.Equal(thread, nav.OpenThread);
    }

    [Fact]
    public void Navigate_StillKeepsWhereTheUserWas()
    {
        var nav = new AppNavigationState();
        nav.OpenNode(0x1234);
        nav.Navigate(AppView.Map);
        nav.Navigate(AppView.Nodes); // a cross-link, not a tab tap
        Assert.Equal(0x1234u, nav.SelectedNode);
    }

    [Fact]
    public void TappingTheActiveMapTab_ClosesTheOpenThread_OnlyWhileTheChatIsDocked()
    {
        var nav = new AppNavigationState();
        var key = ConversationKey.ForDirect(0xAB);
        nav.Navigate(AppView.Map);
        nav.OpenConversationHere(key);

        nav.SelectTab(AppView.Map); // not docked: the thread is not shown on the map, so nothing to reset
        Assert.Equal(key, nav.OpenThread);

        nav.SetMapChatDocked(true);
        nav.SelectTab(AppView.Map);
        Assert.Null(nav.OpenThread);
        Assert.Equal(AppView.Map, nav.CurrentView);
    }

    [Fact]
    public void OpenConversationHere_KeepsTheTab_AndOpenConversationLeavesIt()
    {
        var nav = new AppNavigationState();
        nav.Navigate(AppView.Map);
        var changed = 0;
        nav.OnChanged += () => changed++;

        nav.OpenConversationHere(ConversationKey.ForChannel("LongFast"));
        Assert.Equal(AppView.Map, nav.CurrentView);
        Assert.Equal(ConversationKey.ForChannel("LongFast"), nav.OpenThread);
        Assert.Equal(1, changed);

        nav.OpenConversationHere(ConversationKey.ForChannel("LongFast")); // already open: no change
        Assert.Equal(1, changed);

        nav.OpenConversation(ConversationKey.ForDirect(7));
        Assert.Equal(AppView.Conversations, nav.CurrentView);
    }

    [Fact]
    public void SetMapChatDocked_RaisesOnChangedOnlyWhenItChanges()
    {
        var nav = new AppNavigationState();
        var changed = 0;
        nav.OnChanged += () => changed++;

        nav.SetMapChatDocked(true);
        nav.SetMapChatDocked(true);
        nav.SetMapChatDocked(false);

        Assert.Equal(2, changed);
        Assert.False(nav.MapChatDocked);
    }

    [Fact]
    public void AnUnsentText_WaitsForItsThread_IsHandedOutOnce_AndNeverLandsInAnotherThread()
    {
        var nav = new AppNavigationState();
        var (ann, bob) = (ConversationKey.ForDirect(0x11), ConversationKey.ForDirect(0x22));

        nav.KeepUnsentText(ann, "half a");
        Assert.Equal("half a", nav.TakeUnsentText(ann));
        Assert.Equal("", nav.TakeUnsentText(ann));

        nav.KeepUnsentText(ann, "half a");
        Assert.Equal("", nav.TakeUnsentText(bob));
        Assert.Equal("", nav.TakeUnsentText(ann));

        nav.KeepUnsentText(ann, "half a");
        nav.KeepUnsentText(ann, ""); // sent meanwhile
        Assert.Equal("", nav.TakeUnsentText(ann));
    }
}
