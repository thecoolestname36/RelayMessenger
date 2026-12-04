using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class AppNavigationStateTests
{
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
        nav.ToggleSettingsGroup(SettingsGroup.History);

        nav.SelectTab(AppView.Map);
        nav.SelectTab(AppView.Settings); // coming back keeps what was open
        Assert.True(nav.IsSettingsGroupOpen(SettingsGroup.Position));

        var changed = 0;
        nav.OnChanged += () => changed++;
        nav.SelectTab(AppView.Settings); // the active tab again: the default view
        Assert.False(nav.IsSettingsGroupOpen(SettingsGroup.Position));
        Assert.False(nav.IsSettingsGroupOpen(SettingsGroup.History));
        Assert.Equal(1, changed);

        nav.SelectTab(AppView.Settings); // already the default view: nothing to do
        Assert.Equal(1, changed);
    }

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
        Assert.False(nav.IsSettingsGroupOpen(SettingsGroup.Channels));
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

        nav.OpenChannelEditor(1);
        Assert.Equal(SettingsPage.Channel, nav.SettingsPage);
        Assert.Equal(1, nav.EditingChannel);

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
    public void LeavingSettings_KeepsTheChannelRoute()
    {
        var nav = new AppNavigationState();
        nav.OpenChannelList();
        nav.OpenChannelEditor(0);

        nav.Navigate(AppView.Map);
        nav.Navigate(AppView.Settings);

        Assert.Equal((SettingsPage.Channel, (int?)0), (nav.SettingsPage, nav.EditingChannel));
    }

    [Fact]
    public void CloseConversationIfChannel_ClosesOnlyThatChannelsThread()
    {
        var nav = new AppNavigationState();
        nav.OpenConversation(ConversationKey.ForChannel("Hike"));

        nav.CloseConversationIfChannel("Other");
        Assert.NotNull(nav.OpenThread);

        nav.CloseConversationIfChannel("Hike");
        Assert.Null(nav.OpenThread);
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
        nav.OpenChannelEditor(0);
        var changes = 0;
        nav.OnChanged += () => changes++;

        nav.SelectTab(AppView.Settings);

        Assert.Equal((AppView.Settings, SettingsPage.Root, (int?)null, (AppView?)null), (nav.CurrentView, nav.SettingsPage, nav.EditingChannel, nav.SettingsReturnTo));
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
        nav.OpenChannelEditor(2);

        nav.SelectTab(AppView.Map);
        nav.SelectTab(AppView.Settings);

        Assert.Equal((AppView.Settings, SettingsPage.Channel, (int?)2), (nav.CurrentView, nav.SettingsPage, nav.EditingChannel));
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
}
