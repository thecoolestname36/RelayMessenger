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
