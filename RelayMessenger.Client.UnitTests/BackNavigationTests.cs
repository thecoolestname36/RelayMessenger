using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class BackNavigationTests
{
    private sealed class FakeHistory : IBrowserHistory
    {
        public List<string> Calls { get; } = new();
        /// <summary>What the tab's session storage holds: the view kept by the page load before this one.</summary>
        public string? Kept { get; set; }
        public ValueTask<string?> StartAsync(DotNetObjectReference<BackNavigation> callbacks) { Calls.Add("start"); return ValueTask.FromResult(Kept); }
        public ValueTask KeepViewAsync(string view) { Kept = view; return ValueTask.CompletedTask; }
        public ValueTask PushAsync(int depth) { Calls.Add($"push {depth}"); return ValueTask.CompletedTask; }
        public ValueTask GoAsync(int delta) { Calls.Add($"go {delta}"); return ValueTask.CompletedTask; }
    }

    private readonly AppNavigationState _nav = new();
    private readonly FakeHistory _history = new();
    private readonly BackNavigation _back;

    public BackNavigationTests() => _back = new BackNavigation(_nav, _history);

    [Fact]
    public async Task EachStep_AddsAnEntry_AndBackRestoresThePreviousOne()
    {
        await _back.StartAsync();
        _nav.OpenConversation(ConversationKey.ForChannel("LongFast")); // step 1: a thread
        _nav.Navigate(AppView.Nodes);                                  // step 2: Nodes tab
        _nav.OpenNode(42);                                             // step 3: a node

        Assert.Equal(new[] { "start", "push 1", "push 2", "push 3" }, _history.Calls);

        _back.OnPopState(2); // Back
        Assert.Equal(AppView.Nodes, _nav.CurrentView);
        Assert.Null(_nav.SelectedNode);

        _back.OnPopState(1); // Back
        Assert.Equal(AppView.Conversations, _nav.CurrentView);
        Assert.Equal(ConversationKey.ForChannel("LongFast"), _nav.OpenThread);

        _back.OnPopState(0); // Back: the thread closes; one more Back would leave the app
        Assert.Null(_nav.OpenThread);
        Assert.Equal(0, _back.Depth);
        Assert.Equal(4, _history.Calls.Count); // restoring adds no entries
    }

    [Fact]
    public async Task InAppBack_ToThePreviousStep_GoesBackInTheBrowserToo()
    {
        await _back.StartAsync();
        _nav.OpenConversation(ConversationKey.ForChannel("LongFast"));
        _nav.CloseConversation(); // the arrow in the thread header

        Assert.Equal(new[] { "start", "push 1", "go -1" }, _history.Calls);
        Assert.Equal(0, _back.Depth);
    }

    [Fact]
    public async Task ANodeOpenedFromAMessage_GoesBackToTheThread_WithEitherBack()
    {
        var thread = ConversationKey.ForChannel("LongFast");
        await _back.StartAsync();
        _nav.OpenConversation(thread);

        _nav.OpenNodeFromThread(42);
        _back.OnPopState(1); // the phone's Back
        Assert.Equal((AppView.Conversations, thread, (NodeReturn?)null), (_nav.CurrentView, _nav.OpenThread, _nav.NodeReturnTo));

        _nav.OpenNodeFromThread(42);
        _nav.CloseNode(); // the arrow: no extra step is left behind
        Assert.Equal((AppView.Conversations, thread), (_nav.CurrentView, _nav.OpenThread));
        Assert.Equal(new[] { "start", "push 1", "push 2", "push 2", "go -1" }, _history.Calls);
    }

    [Fact]
    public async Task ChannelEditorFromConversations_BackReturnsToConversations()
    {
        await _back.StartAsync();
        _nav.OpenChannelEditor(null); // the "+" button → Add channel

        _back.OnPopState(0);

        Assert.Equal(AppView.Conversations, _nav.CurrentView);
        Assert.Equal(SettingsPage.Root, _nav.SettingsPage);
    }

    [Fact]
    public async Task UnsavedChannelEdits_HoldEveryWayOut_UntilDiscard()
    {
        await _back.StartAsync();
        _nav.OpenChannelList();
        _nav.OpenChannelEditor("LongFast");
        var dirty = true;
        _nav.HasUnsavedEdits = () => dirty;

        _nav.CloseSettingsPage();          // the Back arrow
        Assert.Equal(SettingsPage.Channel, _nav.SettingsPage);
        Assert.True(_nav.LeavePending);
        _nav.CancelLeave();                // Keep editing
        Assert.False(_nav.LeavePending);

        _nav.SelectTab(AppView.Map);       // another tab
        Assert.Equal(AppView.Settings, _nav.CurrentView);
        Assert.True(_nav.LeavePending);
        _nav.ConfirmLeave();               // Discard: the tab switch goes ahead
        Assert.Equal(AppView.Map, _nav.CurrentView);
        Assert.Null(_nav.HasUnsavedEdits);
    }

    [Fact]
    public async Task BrowserBack_FromTheEditorWithUnsavedEdits_StaysAndAsks_ThenDiscardGoesBack()
    {
        await _back.StartAsync();
        _nav.OpenChannelList();             // step 1
        _nav.OpenChannelEditor("LongFast");          // step 2
        _nav.HasUnsavedEdits = () => true;
        _history.Calls.Clear();

        _back.OnPopState(1);                // the browser's Back
        Assert.Equal(SettingsPage.Channel, _nav.SettingsPage);
        Assert.True(_nav.LeavePending);
        Assert.Equal(new[] { "go 1" }, _history.Calls); // back on the editor's entry

        _nav.ConfirmLeave();                // the app leaves at once: the browser does not report a move we ask for
        Assert.Equal(SettingsPage.Channels, _nav.SettingsPage);
        Assert.Equal(new[] { "go 1", "go -1" }, _history.Calls);
        Assert.Equal(1, _back.Depth);
        Assert.False(_nav.LeavePending);
    }

    // ---- What a step was about is gone ----

    /// <summary>A channel removed on its settings page, opened from its thread: Back must not open the editor of the channel that took its place in the list.</summary>
    [Fact]
    public async Task RemovingAChannel_LeavesNoStepBackToIt()
    {
        var channels = new HashSet<string> { "LongFast", "Alpha", "Beta" };
        _back.ThreadExists = key => channels.Contains(key.Channel!);
        await _back.StartAsync();
        _nav.OpenConversation(ConversationKey.ForChannel("Alpha")); // step 1
        _nav.OpenChannelEditor("Alpha");                            // step 2

        channels.Remove("Alpha");
        _nav.CloseRemovedChannel("Alpha");

        Assert.Equal((AppView.Conversations, null, SettingsPage.Root), (_nav.CurrentView, _nav.OpenThread, _nav.SettingsPage));
        Assert.Equal(0, _back.Depth); // the first screen again: the next Back leaves the app
        Assert.Equal("go -2", _history.Calls[^1]);
    }

    [Fact]
    public async Task RemovingAChannel_FromTheList_GoesBackToTheList()
    {
        var channels = new HashSet<string> { "LongFast", "Alpha" };
        _back.ThreadExists = key => channels.Contains(key.Channel!);
        await _back.StartAsync();
        _nav.OpenChannelList();
        _nav.OpenChannelEditor("Alpha");

        channels.Remove("Alpha");
        _nav.CloseRemovedChannel("Alpha");

        Assert.Equal(SettingsPage.Channels, _nav.SettingsPage);
        Assert.Equal(1, _back.Depth);
        _back.OnPopState(0);
        Assert.Equal(AppView.Conversations, _nav.CurrentView);
    }

    [Fact]
    public async Task Back_PassesOverStepsWhoseConversationIsGone()
    {
        var gone = false;
        _back.ThreadExists = key => !gone || key != Dm;
        await _back.StartAsync();
        _nav.OpenConversation(Dm);              // step 1
        _nav.OpenDirectSettings(Dm.DirectNode!.Value); // step 2
        _nav.Navigate(AppView.Conversations);   // step 3: the thread, over its settings
        _nav.CloseConversation();               // step 4: the list
        _history.Calls.Clear();
        gone = true;                            // deleted from the list

        _back.OnPopState(3);

        Assert.Equal((AppView.Conversations, null, SettingsPage.Root), (_nav.CurrentView, _nav.OpenThread, _nav.SettingsPage));
        Assert.Equal(0, _back.Depth);
        Assert.Equal(new[] { "go -3" }, _history.Calls);
    }

    /// <summary>A step on another tab keeps its place: only the thread it remembered is gone.</summary>
    [Fact]
    public async Task AStepOnAnotherTab_IsShownWithoutTheThreadThatIsGone()
    {
        var gone = false;
        _back.ThreadExists = _ => !gone;
        await _back.StartAsync();
        _nav.OpenConversation(Dm);
        _nav.OpenNode(42);
        _nav.Navigate(AppView.Map);
        gone = true;

        _back.OnPopState(2);

        Assert.Equal((AppView.Nodes, 42u, null), (_nav.CurrentView, _nav.SelectedNode, _nav.OpenThread));
    }

    [Fact]
    public async Task DirectSettings_AreAStep_BackRestoresTheThread_AndForwardTheSettingsPage()
    {
        await _back.StartAsync();
        var thread = ConversationKey.ForDirect(0xABCD);
        _nav.OpenConversation(thread);      // step 1
        _nav.OpenDirectSettings(0xABCD);    // step 2

        Assert.Equal(new[] { "start", "push 1", "push 2" }, _history.Calls);

        _back.OnPopState(1); // the browser's Back
        Assert.Equal((AppView.Conversations, SettingsPage.Root, thread), (_nav.CurrentView, _nav.SettingsPage, _nav.OpenThread));
        Assert.Null(_nav.EditingDirect);
    }

    [Fact]
    public async Task DirectSettings_BackInTheApp_GoesBackInTheBrowserToo()
    {
        await _back.StartAsync();
        _nav.OpenConversation(ConversationKey.ForDirect(5)); // step 1
        _nav.OpenDirectSettings(5);                          // step 2

        _nav.CloseSettingsPage(); // the title bar's Back lands on step 1

        Assert.Equal(new[] { "start", "push 1", "push 2", "go -1" }, _history.Calls);
        Assert.Equal(1, _back.Depth);
    }

    [Fact]
    public async Task DirectSettings_FromTheMapTab_RestoreReturnsToTheMapWithItsThread()
    {
        await _back.StartAsync();
        _nav.SetMapChatDocked(true);
        _nav.Navigate(AppView.Map);
        _nav.OpenConversationHere(ConversationKey.ForDirect(5));
        _nav.OpenDirectSettings(5);

        _back.OnPopState(_back.Depth - 1);

        Assert.Equal((AppView.Map, SettingsPage.Root, ConversationKey.ForDirect(5)), (_nav.CurrentView, _nav.SettingsPage, _nav.OpenThread));
    }

    [Fact]
    public async Task UnsavedChannelOrder_HoldsOpeningAChannel_UntilDiscard()
    {
        await _back.StartAsync();
        _nav.OpenChannelList();
        _nav.HasUnsavedEdits = () => true; // the list's draft order

        _nav.OpenChannelEditor("Hike");
        Assert.Equal(SettingsPage.Channels, _nav.SettingsPage);
        Assert.True(_nav.LeavePending);

        _nav.ConfirmLeave();
        Assert.Equal(SettingsPage.Channel, _nav.SettingsPage);
        Assert.Equal("Hike", _nav.EditingChannel);
    }

    [Fact]
    public async Task AHeldSettingsShortcut_LeavesNoScrollTargetBehind_UnlessDiscarded()
    {
        await _back.StartAsync();
        _nav.OpenChannelEditor("LongFast");
        _nav.HasUnsavedEdits = () => true;

        _nav.OpenSettingsGroup(SettingsGroup.Position); // held: the editor has unsaved changes
        Assert.True(_nav.LeavePending);
        _nav.CancelLeave();                             // Keep editing
        Assert.Null(_nav.PendingSettingsFocus);         // Settings must not scroll there later

        _nav.OpenSettingsGroup(SettingsGroup.Position);
        _nav.ConfirmLeave();                            // Discard: the navigation completes, scroll target included
        Assert.Equal(AppView.Settings, _nav.CurrentView);
        Assert.Equal(SettingsGroup.Position, _nav.PendingSettingsFocus);
    }

    [Fact]
    public async Task NoUnsavedEdits_LeavesTheEditorWithoutAsking()
    {
        await _back.StartAsync();
        _nav.OpenChannelList();
        _nav.OpenChannelEditor("LongFast");
        _nav.HasUnsavedEdits = () => false;

        _nav.CloseSettingsPage();

        Assert.Equal(SettingsPage.Channels, _nav.SettingsPage);
        Assert.False(_nav.LeavePending);
    }

    [Fact]
    public async Task AnInvite_OpensTheChannelPage_AndJoiningLeavesNoStepBackToIt()
    {
        await _back.StartAsync();
        _nav.OpenChannelInvite(new ChannelConfig("Hike", "AQ=="));
        Assert.Equal((AppView.Settings, SettingsPage.Channel, "Hike"), (_nav.CurrentView, _nav.SettingsPage, _nav.InviteChannel?.Name));

        _nav.FinishInvite(ConversationKey.ForChannel("Hike"));

        Assert.Equal((AppView.Conversations, ConversationKey.ForChannel("Hike"), SettingsPage.Root), (_nav.CurrentView, _nav.OpenThread!, _nav.SettingsPage));
        Assert.Equal(1, _back.Depth); // the thread took the invite's place
        _back.OnPopState(0);
        Assert.Equal(AppView.Conversations, _nav.CurrentView);
        Assert.Null(_nav.OpenThread);
        Assert.Null(_nav.EditingInvite);
    }

    [Fact]
    public async Task CancellingAnInvite_GoesBackToWhereItWasOpened()
    {
        await _back.StartAsync();
        _nav.Navigate(AppView.Map);
        _nav.OpenChannelInvite(new ChannelConfig("Hike", "AQ=="));
        _nav.FinishInvite(null);
        Assert.Equal((AppView.Map, (ChannelConfig?)null), (_nav.CurrentView, _nav.InviteChannel));
        Assert.Equal("go -1", _history.Calls[^1]);
    }

    [Fact]
    public async Task AnInviteOpenWhenTheAppStarts_IsNoStepOnceAnswered()
    {
        _nav.OpenChannelInvite(new ChannelConfig("Hike", "AQ==")); // the link the app was opened with
        await _back.StartAsync();
        _nav.FinishInvite(null);
        Assert.Equal(AppView.Conversations, _nav.CurrentView);
        Assert.Equal(0, _back.Depth);
    }

    [Fact]
    public async Task AnInviteSurvivesAnotherTab_ButAnAnsweredOneNeverComesBack()
    {
        await _back.StartAsync();
        _nav.OpenChannelInvite(new ChannelConfig("Hike", "AQ=="));
        _nav.SelectTab(AppView.Nodes);
        _nav.SelectTab(AppView.Settings);
        Assert.NotNull(_nav.EditingInvite);
        Assert.Equal("Hike", _nav.InviteChannel?.Name);

        _nav.FinishInvite(null);
        _back.OnPopState(1); // the step from before visiting Nodes still names the invite
        Assert.Null(_nav.EditingInvite);
        Assert.Equal(SettingsPage.Root, _nav.SettingsPage);
    }

    [Fact]
    public async Task AnAddedChannelsThread_TakesThePlaceOfTheNewChannelPage()
    {
        await _back.StartAsync();
        _nav.OpenChannelEditor(null);
        _nav.OpenAddedChannel(ConversationKey.ForChannel("Hike"));
        Assert.Equal((AppView.Conversations, ConversationKey.ForChannel("Hike")), (_nav.CurrentView, _nav.OpenThread!));
        Assert.Equal(1, _back.Depth);
        _back.OnPopState(0);
        Assert.Equal((AppView.Conversations, SettingsPage.Root), (_nav.CurrentView, _nav.SettingsPage));
        Assert.Null(_nav.OpenThread);
    }

    [Fact]
    public void AddingAChannel_AfterAnInvite_IsAnEmptyPage()
    {
        _nav.OpenChannelInvite(new ChannelConfig("Hike", "AQ=="));
        _nav.OpenChannelEditor(null);
        Assert.Null(_nav.EditingInvite);
    }

    [Fact]
    public async Task Forward_ToAStepThatWasUndone_StaysPut()
    {
        await _back.StartAsync();
        _nav.Navigate(AppView.Map);
        _back.OnPopState(0); // Back to Conversations

        _back.OnPopState(1); // Forward: that step is gone

        Assert.Equal(AppView.Conversations, _nav.CurrentView);
        Assert.Equal("go -1", _history.Calls[^1]);
    }

    [Fact]
    public async Task ChangesThatBackWouldNotUndo_AddNoEntries()
    {
        await _back.StartAsync();
        _nav.ToggleSettingsGroup(SettingsGroup.Security); // accordion only
        _nav.Navigate(AppView.Conversations);            // already there

        Assert.Equal(new[] { "start" }, _history.Calls);
    }

    // ---- The page is loaded again in the same tab: back to the view the user left ----

    private static readonly ConversationKey Dm = ConversationKey.ForDirect(0x60f660d3);

    /// <summary>A new page load in the same tab: new services, the same session storage.</summary>
    private (AppNavigationState Nav, BackNavigation Back, FakeHistory History) Reloaded()
    {
        var nav = new AppNavigationState();
        var history = new FakeHistory { Kept = _history.Kept };
        return (nav, new BackNavigation(nav, history), history);
    }

    [Fact]
    public async Task AfterAReload_TheOpenDmIsBack_AndBackLeadsToTheConversationList()
    {
        await _back.StartAsync();
        _nav.OpenConversation(Dm);

        var (nav, back, history) = Reloaded();
        await back.StartAsync();
        Assert.Null(nav.OpenThread); // the first screen, until the kept view is restored

        Assert.True(back.RestoreView());

        Assert.Equal((AppView.Conversations, Dm), (nav.CurrentView, nav.OpenThread));
        Assert.Equal(new[] { "start", "push 1" }, history.Calls); // the first screen is the step under it
        back.OnPopState(0);
        Assert.Null(nav.OpenThread);
    }

    [Fact]
    public async Task AfterAReload_TheTabAndTheNodeAreBack()
    {
        await _back.StartAsync();
        _nav.OpenConversation(Dm);
        _nav.OpenNodeFromThread(42);

        var (nav, back, _) = Reloaded();
        await back.StartAsync();
        Assert.True(back.RestoreView());

        Assert.Equal((AppView.Nodes, (uint?)42, Dm), (nav.CurrentView, nav.SelectedNode, nav.OpenThread));
        nav.CloseNode(); // the arrow in the details still returns to the thread
        Assert.Equal((AppView.Conversations, Dm), (nav.CurrentView, nav.OpenThread));
    }

    [Fact]
    public async Task AThreadThatNoLongerExists_IsNotOpened_OnlyItsTab()
    {
        await _back.StartAsync();
        _nav.Navigate(AppView.Map);
        _nav.OpenConversationHere(Dm);

        var (nav, back, _) = Reloaded();
        await back.StartAsync();
        back.ThreadExists = _ => false;
        Assert.True(back.RestoreView());

        Assert.Equal((AppView.Map, (ConversationKey?)null), (nav.CurrentView, nav.OpenThread));
    }

    [Fact]
    public async Task TheViewIsRestoredOnce_AndNotOverWhereTheUserAlreadyWent()
    {
        await _back.StartAsync();
        _nav.OpenConversation(Dm);

        var (nav, back, _) = Reloaded();
        await back.StartAsync();
        nav.Navigate(AppView.Settings); // the user was faster than the restore
        Assert.False(back.RestoreView());
        Assert.Equal(AppView.Settings, nav.CurrentView);
        Assert.False(back.RestoreView());
    }

    [Fact]
    public async Task TheKeptViewFollowsEveryStep_AlsoBack_AndAFirstLoadHasNone()
    {
        await _back.StartAsync();
        Assert.False(_back.RestoreView()); // nothing was kept: a new tab starts on the first screen
        Assert.Null(_history.Kept);

        _nav.OpenConversation(Dm);
        Assert.Equal(SavedView.Write(_nav.Snapshot()), _history.Kept);
        _back.OnPopState(0); // Back to the list
        Assert.True(SavedView.TryRead(_history.Kept, out var kept));
        Assert.Null(kept.Thread);
    }

    [Fact]
    public async Task APageLoadedTwiceInARow_StillHoldsTheViewTheUserLeft()
    {
        await _back.StartAsync();
        _nav.OpenConversation(Dm);
        var left = _history.Kept;

        var (nav, back, history) = Reloaded();
        await back.StartAsync();
        nav.OpenSettingsGroup(SettingsGroup.User); // something changes the view before the restore: the page is loaded again
        Assert.Equal(left, history.Kept);
    }

    [Fact]
    public async Task AScreenWithADraft_IsNotKept_TheViewFallsBackToWhereItWasOpenedFrom()
    {
        await _back.StartAsync();
        _nav.Navigate(AppView.Settings);
        _nav.OpenChannelList();
        _nav.OpenChannelEditor(null); // the new channel page

        var (nav, back, _) = Reloaded();
        await back.StartAsync();
        back.RestoreView();

        Assert.Equal((AppView.Settings, SettingsPage.Channels, (string?)null), (nav.CurrentView, nav.SettingsPage, nav.EditingChannel));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("2;0;;;0;;;;")]          // another version
    [InlineData("1;9;;;0;;;;")]          // no such tab
    [InlineData("1;0;x5;;0;;;;")]        // no such thread kind
    [InlineData("1;0;d-5;;0;;;;")]
    [InlineData("1;3;;;2;;;;")]          // the channel editor is never kept
    [InlineData("1;3;;;3;;;;")]          // a DM's settings without the DM
    [InlineData("1;0;;;0;;;;;")]         // too many fields
    public async Task ADamagedKeptView_IsIgnored(string? kept)
    {
        _history.Kept = kept;
        await _back.StartAsync();
        Assert.False(SavedView.TryRead(kept, out _));
        Assert.False(_back.RestoreView());
        Assert.Equal(AppView.Conversations, _nav.CurrentView);
    }

    [Fact]
    public void AKeptView_ReadsBackAsItWasWritten_AChannelNameWithAnyCharacters()
    {
        var step = new NavStep(AppView.Settings, ConversationKey.ForChannel("a;b c/ü"), 7, SettingsPage.Direct, null, AppView.Map, 0x60f660d3, new NodeReturn(AppView.Conversations, 9));
        Assert.True(SavedView.TryRead(SavedView.Write(step), out var read));
        Assert.Equal(step, read);

        var plain = new NavStep(AppView.Conversations, Dm, null, SettingsPage.Root, null, null, null);
        Assert.True(SavedView.TryRead(SavedView.Write(plain), out read));
        Assert.Equal(plain, read);
    }

    [Fact]
    public void TheChannelEditor_OpenedFromAThread_IsKeptAsThatThread()
    {
        var editing = new NavStep(AppView.Settings, ConversationKey.ForChannel("LongFast"), null, SettingsPage.Channel, "LongFast", AppView.Conversations, null);
        Assert.Equal(new NavStep(AppView.Conversations, ConversationKey.ForChannel("LongFast"), null, SettingsPage.Root, null, null, null), SavedView.Kept(editing));
    }
}
