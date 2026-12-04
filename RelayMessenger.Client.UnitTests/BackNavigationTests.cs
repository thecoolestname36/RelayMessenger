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
        public ValueTask StartAsync(DotNetObjectReference<BackNavigation> callbacks) { Calls.Add("start"); return ValueTask.CompletedTask; }
        public ValueTask PushAsync(int depth) { Calls.Add($"push {depth}"); return ValueTask.CompletedTask; }
        public ValueTask BackAsync() { Calls.Add("back"); return ValueTask.CompletedTask; }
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

        Assert.Equal(new[] { "start", "push 1", "back" }, _history.Calls);
        Assert.Equal(0, _back.Depth);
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
        _nav.OpenChannelEditor(0);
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
        _nav.OpenChannelEditor(0);          // step 2
        _nav.HasUnsavedEdits = () => true;
        _history.Calls.Clear();

        _back.OnPopState(1);                // the browser's Back
        Assert.Equal(SettingsPage.Channel, _nav.SettingsPage);
        Assert.True(_nav.LeavePending);
        Assert.Equal(new[] { "go 1" }, _history.Calls); // back on the editor's entry

        _nav.ConfirmLeave();
        Assert.Equal(new[] { "go 1", "go -1" }, _history.Calls);
        _back.OnPopState(1);                // that Back arrives: nothing to lose now
        Assert.Equal(SettingsPage.Channels, _nav.SettingsPage);
    }

    [Fact]
    public async Task UnsavedChannelOrder_HoldsOpeningAChannel_UntilDiscard()
    {
        await _back.StartAsync();
        _nav.OpenChannelList();
        _nav.HasUnsavedEdits = () => true; // the list's draft order

        _nav.OpenChannelEditor(1);
        Assert.Equal(SettingsPage.Channels, _nav.SettingsPage);
        Assert.True(_nav.LeavePending);

        _nav.ConfirmLeave();
        Assert.Equal(SettingsPage.Channel, _nav.SettingsPage);
        Assert.Equal(1, _nav.EditingChannel);
    }

    [Fact]
    public async Task AHeldShowOnMap_LeavesNoMapFocusBehind_UnlessDiscarded()
    {
        await _back.StartAsync();
        _nav.OpenChannelEditor(0);
        _nav.HasUnsavedEdits = () => true;

        _nav.ShowOnMap(42);                 // held: the editor has unsaved changes
        Assert.True(_nav.LeavePending);
        _nav.CancelLeave();                 // Keep editing
        Assert.Null(_nav.ConsumeMapFocus()); // the Map tab must not jump to that node later

        _nav.ShowOnMap(42);
        _nav.ConfirmLeave();                // Discard: the navigation completes, focus included
        Assert.Equal(AppView.Map, _nav.CurrentView);
        Assert.Equal(42u, _nav.ConsumeMapFocus());
    }

    [Fact]
    public async Task Discard_FromTheBrowsersBack_KeepsTheGuardUntilThatBackArrives()
    {
        await _back.StartAsync();
        _nav.OpenChannelList();
        _nav.OpenChannelEditor(0);
        _nav.HasUnsavedEdits = () => true;

        _back.OnPopState(1);
        _nav.ConfirmLeave();

        Assert.NotNull(_nav.HasUnsavedEdits); // still on the editor: a Back that never arrives must not unguard it
        _back.OnPopState(1);                  // it arrives
        Assert.Equal(SettingsPage.Channels, _nav.SettingsPage);
    }

    [Fact]
    public async Task NoUnsavedEdits_LeavesTheEditorWithoutAsking()
    {
        await _back.StartAsync();
        _nav.OpenChannelList();
        _nav.OpenChannelEditor(0);
        _nav.HasUnsavedEdits = () => false;

        _nav.CloseSettingsPage();

        Assert.Equal(SettingsPage.Channels, _nav.SettingsPage);
        Assert.False(_nav.LeavePending);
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
}
