namespace RelayMessenger.Client.Services;

/// <summary>Tabs of the single-page app shell (bottom navigation bar).</summary>
public enum AppView
{
    Conversations,
    Nodes,
    Map,
    Settings,
    Connection,
}

/// <summary>The collapsible groups (<c>PrefAccordion</c>) on the Settings-style pages: Settings, then Connection.</summary>
public enum SettingsGroup
{
    User,
    Security,
    Channels,
    Position,
    NodeDatabase,

    // Connection tab (SettingsGroups.TabOf).
    ConnectionDetails,
    RadioSetup,
    ServicesConnection,
    Access,
    History,
    Notifications,
}

public static class SettingsGroups
{
    /// <summary>The tab whose page shows <paramref name="group"/>.</summary>
    public static AppView TabOf(SettingsGroup group) => group >= SettingsGroup.ConnectionDetails ? AppView.Connection : AppView.Settings;
}

/// <summary>Which screen the Settings tab shows: the accordion page, or the channel list / editor or a direct message's settings under it.</summary>
public enum SettingsPage
{
    Root,
    Channels,
    Channel,
    Direct,
}

/// <summary>
/// Identifies a conversation: a channel (by name) or a direct-message thread with a node.
/// Exactly one of <see cref="Channel"/> / <see cref="DirectNode"/> is set.
/// </summary>
public sealed record ConversationKey(string? Channel, uint? DirectNode)
{
    public static ConversationKey ForChannel(string name) => new(name, null);
    public static ConversationKey ForDirect(uint nodeNum) => new(null, nodeNum);
    public bool IsDirect => DirectNode.HasValue;
}

/// <summary>A node the Map tab should go to, and the channel its pin is on (null: our own node, whose pin needs no channel, or, with InDm, a position that came in a DM: drawn whatever is checked).</summary>
public sealed record MapTarget(uint Node, string? Channel, bool InDm = false);

/// <summary>Where Back in a node's details goes when they were opened from a thread: that tab, and the node the Nodes tab showed before.</summary>
public sealed record NodeReturn(AppView View, uint? Node);

/// <summary>One step of in-app navigation, for the browser's Back button (<see cref="BackNavigation"/>).</summary>
public sealed record NavStep(AppView View, ConversationKey? Thread, uint? Node, SettingsPage SettingsPage, int? EditingChannel, AppView? SettingsReturnTo, uint? EditingDirect, NodeReturn? NodeReturnTo = null, int? EditingInvite = null);

/// <summary>
/// UI navigation state shared by the shell and its views (scoped = one per browser tab).
/// Views call <see cref="Navigate"/>, <see cref="OpenConversation"/> or <see cref="OpenNode"/> to
/// cross-link (e.g. Nodes → "Message" opens a DM thread in Conversations).
/// </summary>
public sealed class AppNavigationState
{
    public AppView CurrentView { get; private set; } = AppView.Conversations;

    /// <summary>The open conversation thread in the Conversations view; null shows the conversation list.</summary>
    public ConversationKey? OpenThread { get; private set; }

    /// <summary>The open thread while it is on screen: in the Conversations tab, or in the map's docked chat while the Map tab shows.</summary>
    public ConversationKey? ShownThread => CurrentView == AppView.Conversations || (CurrentView == AppView.Map && MapChatDocked) ? OpenThread : null;

    private (ConversationKey Thread, string Text)? _unsent;

    /// <summary>The thread's view goes away (another tab, the chat's settings): what was typed but not sent waits for it.</summary>
    public void KeepUnsentText(ConversationKey thread, string text) => _unsent = string.IsNullOrEmpty(text) ? null : (thread, text);

    /// <summary>The text that waited for <paramref name="thread"/>, else an empty one. Handed out once; another thread's is dropped.</summary>
    public string TakeUnsentText(ConversationKey? thread)
    {
        var text = _unsent is { } kept && kept.Thread.Equals(thread) ? kept.Text : string.Empty;
        _unsent = null;
        return text;
    }

    /// <summary>
    /// Settings and Connection groups whose accordion is expanded. None at first, so both pages open as a tidy list; the
    /// header's profile and location buttons expand a Settings one (<see cref="OpenSettingsGroup"/>). Kept across tab
    /// switches; tapping the active Settings or Connection tab collapses that page's groups again.
    /// </summary>
    private readonly HashSet<SettingsGroup> _openSettingsGroups = [];

    /// <summary>The screen the Settings tab shows. Kept when another tab is selected; tapping the active Settings tab resets it to <see cref="SettingsPage.Root"/>.</summary>
    public SettingsPage SettingsPage { get; private set; } = SettingsPage.Root;

    /// <summary>Index of the channel being edited on <see cref="SettingsPage.Channel"/>; null means a new channel.</summary>
    public int? EditingChannel { get; private set; }

    /// <summary>The invite (a number per invite) whose channel <see cref="SettingsPage.Channel"/> offers to join, or null.</summary>
    public int? EditingInvite { get; private set; }

    /// <summary>The channel of the invite being answered (<see cref="EditingInvite"/>).</summary>
    public ChannelConfig? InviteChannel { get; private set; }

    private int _lastInvite;

    /// <summary>The peer whose direct message settings <see cref="SettingsPage.Direct"/> shows.</summary>
    public uint? EditingDirect { get; private set; }

    /// <summary>The tab a channel editor or direct message settings page was opened from (e.g. Conversations, or Map with the chat docked); Back returns there. Null when opened from the channel list.</summary>
    public AppView? SettingsReturnTo { get; private set; }

    /// <summary>
    /// The Map tab shows the conversations beside the map (stacked on phones, side by side on wide screens). The choice
    /// itself is saved by <see cref="MapChatDock"/>; it lives here so a tap on the active Map tab knows what to reset.
    /// </summary>
    public bool MapChatDocked { get; private set; }

    public event Action? OnChanged;

    /// <summary>Where the user is now: tab, open thread, selected node and settings screen.</summary>
    public NavStep Snapshot() => new(CurrentView, OpenThread, SelectedNode, SettingsPage, EditingChannel, SettingsReturnTo, EditingDirect, NodeReturnTo, EditingInvite);

    /// <summary>Goes back to an earlier <see cref="Snapshot"/> (the browser's Back button).</summary>
    public void Restore(NavStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        CurrentView = step.View;
        OpenThread = step.Thread;
        SelectedNode = step.Node;
        SettingsPage = step.SettingsPage;
        EditingChannel = step.EditingChannel;
        SettingsReturnTo = step.SettingsReturnTo;
        EditingDirect = step.EditingDirect;
        NodeReturnTo = step.NodeReturnTo;
        EditingInvite = step.EditingInvite;
        // An invite that was answered meanwhile cannot be answered again: its page is gone.
        if (EditingInvite is not null && (InviteChannel is null || EditingInvite != _lastInvite)) ResetSettingsRoute();
        _shown = Snapshot();
        _discardUntil = 0; // the confirmed leave arrived
        OnChanged?.Invoke();
    }

    // ---- Unsaved edits: a sub-page editor with a draft (the channel editor) is never left silently. ----

    // The screen last shown (null until the first change): what a blocked change returns to.
    private NavStep? _shown;
    private Action? _pendingLeave;
    // "Discard" lets exactly the confirmed leave through. It is open for a few seconds, not "until cleared", so a leave that
    // never arrives (the browser's Back dropped) leaves the page guarded as before.
    private long _discardUntil;
    private bool Discarding => Environment.TickCount64 < _discardUntil;

    /// <summary>Set by an open editor with a draft (true = it has unsaved changes); cleared when it goes away.</summary>
    public Func<bool>? HasUnsavedEdits { get; set; }

    /// <summary>A change would have left the editor with unsaved changes: the editor asks "Discard changes?".</summary>
    public bool LeavePending => _pendingLeave is not null;

    /// <summary>Whether going to <paramref name="target"/> would leave the channel editor or list while it has unsaved changes.</summary>
    public bool WouldLoseEdits(NavStep target) => LeavesDirtyEditor(_shown ?? Snapshot(), target);

    /// <summary>Holds a leave until the user answers "Discard changes?" (the browser's Back, see <see cref="BackNavigation"/>).</summary>
    public void RequestLeave(Action leave)
    {
        _pendingLeave = leave ?? throw new ArgumentNullException(nameof(leave));
        OnChanged?.Invoke();
    }

    /// <summary>"Discard": the draft is dropped and the held change goes ahead.</summary>
    public void ConfirmLeave()
    {
        var leave = _pendingLeave;
        _pendingLeave = null;
        _discardUntil = Environment.TickCount64 + 3000;
        if (leave is not null) leave();
        else OnChanged?.Invoke();
        // Left the channel pages: nothing is guarded any more (their Dispose also clears it). A leave that is still on its way
        // (the browser's Back) is ended by Restore.
        if (CurrentView != AppView.Settings || SettingsPage is not (SettingsPage.Channel or SettingsPage.Channels))
        {
            HasUnsavedEdits = null;
            _discardUntil = 0;
        }
    }

    /// <summary>"Keep editing": the held change is dropped.</summary>
    public void CancelLeave()
    {
        if (_pendingLeave is null) return;
        _pendingLeave = null;
        OnChanged?.Invoke();
    }

    // A sub-page with a draft (the channel editor, or the channel list's order) is being left.
    private bool LeavesDirtyEditor(NavStep from, NavStep to)
        => from.View == AppView.Settings && from.SettingsPage is SettingsPage.Channel or SettingsPage.Channels
           && (to.View != AppView.Settings || to.SettingsPage != from.SettingsPage || to.EditingChannel != from.EditingChannel || to.EditingInvite != from.EditingInvite)
           && !Discarding
           && HasUnsavedEdits?.Invoke() == true;

    private void SetStep(NavStep step)
    {
        CurrentView = step.View;
        OpenThread = step.Thread;
        SelectedNode = step.Node;
        SettingsPage = step.SettingsPage;
        EditingChannel = step.EditingChannel;
        SettingsReturnTo = step.SettingsReturnTo;
        EditingDirect = step.EditingDirect;
        NodeReturnTo = step.NodeReturnTo;
        EditingInvite = step.EditingInvite;
    }

    // Every in-app change ends here: one that would leave the editor's unsaved changes is held (the screen stays)
    // until the user answers "Discard changes?".
    private void Changed()
    {
        var now = Snapshot();
        if (_shown is { } shown && LeavesDirtyEditor(shown, now))
        {
            SetStep(shown);
            // The change set some side state before it got here (a settings group to scroll to):
            // it is set aside while the change is held and comes back only if the user discards.
            var (settingsFocus, positionFocus) = (PendingSettingsFocus, FocusPositionSection);
            PendingSettingsFocus = null;
            FocusPositionSection = false;
            _pendingLeave = () =>
            {
                (PendingSettingsFocus, FocusPositionSection) = (settingsFocus, positionFocus);
                SetStep(now);
                Changed();
            };
            OnChanged?.Invoke();
            return;
        }
        _shown = now;
        OnChanged?.Invoke();
    }

    public bool IsSettingsGroupOpen(SettingsGroup group) => _openSettingsGroups.Contains(group);

    public void ToggleSettingsGroup(SettingsGroup group)
    {
        if (!_openSettingsGroups.Remove(group)) _openSettingsGroups.Add(group);
    }

    private bool HasOpenGroup(AppView tab) => _openSettingsGroups.Any(g => SettingsGroups.TabOf(g) == tab);

    private void CollapseGroups(AppView tab) => _openSettingsGroups.RemoveWhere(g => SettingsGroups.TabOf(g) == tab);

    /// <summary>
    /// Cross-link to a tab (no tap on the nav bar): shows it and keeps whatever sub-screen it had.
    /// </summary>
    public void Navigate(AppView view)
    {
        if (CurrentView == view) return;
        CurrentView = view;
        Changed();
    }

    private MapTarget? _mapTarget;

    /// <summary>"Show on map" in a node's details: the Map tab, centred on that node. Back returns to the details.</summary>
    public void ShowOnMap(MapTarget target)
    {
        _mapTarget = target ?? throw new ArgumentNullException(nameof(target));
        CurrentView = AppView.Map;
        Changed();
    }

    /// <summary>The node the map was asked to show, once: the Map tab takes it when it is shown and ready.</summary>
    public MapTarget? TakeMapTarget()
    {
        var target = _mapTarget;
        _mapTarget = null;
        return target;
    }

    /// <summary>
    /// A nav bar tab was tapped (bottom bar or sidebar), as in a standard mobile tab bar. Tapping a different tab
    /// only switches to it and keeps its sub-screen (open thread, selected node, Settings page, channel editor).
    /// Tapping the tab that is already active resets it to its base screen: the conversation list, the node list
    /// or Settings' main page with every accordion collapsed (the Map tab, with the chat docked on it, closes the open thread). Other tabs are untouched.
    /// </summary>
    public void SelectTab(AppView view)
    {
        if (CurrentView != view)
        {
            CurrentView = view;
            Changed();
            return;
        }
        var changed = false;
        switch (view)
        {
            case AppView.Conversations when OpenThread is not null:
            case AppView.Map when MapChatDocked && OpenThread is not null: // the docked chat shows the same thread
                OpenThread = null;
                changed = true;
                break;
            case AppView.Nodes when SelectedNode is not null:
                SelectedNode = null;
                NodeReturnTo = null;
                changed = true;
                break;
            case AppView.Settings when SettingsPage != SettingsPage.Root || EditingChannel is not null || EditingDirect is not null || SettingsReturnTo is not null || HasOpenGroup(AppView.Settings):
                ResetSettingsRoute();
                CollapseGroups(AppView.Settings);
                changed = true;
                break;
            case AppView.Connection when HasOpenGroup(AppView.Connection):
                CollapseGroups(AppView.Connection);
                changed = true;
                break;
        }
        if (changed) Changed();
    }

    /// <summary>Settings → Channels: shows the list of channels.</summary>
    public void OpenChannelList()
    {
        CurrentView = AppView.Settings;
        SettingsPage = SettingsPage.Channels;
        EditingChannel = null;
        EditingInvite = null;
        EditingDirect = null;
        SettingsReturnTo = null;
        Changed();
    }

    /// <summary>Set when the channel editor is opened to its Position section; the editor consumes it after it first renders.</summary>
    public bool FocusPositionSection { get; set; }

    /// <summary>
    /// Opens the editor for the channel at <paramref name="index"/> (or a new channel when null). From another tab
    /// (Conversations) it remembers that tab so <see cref="CloseSettingsPage"/> goes back there; from the channel list it
    /// goes back to the list. <paramref name="focusPosition"/> scrolls to its Position section.
    /// </summary>
    public void OpenChannelEditor(int? index, bool focusPosition = false)
    {
        FocusPositionSection = focusPosition;
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        SettingsReturnTo = CurrentView == AppView.Settings ? SettingsReturnTo : CurrentView;
        CurrentView = AppView.Settings;
        SettingsPage = SettingsPage.Channel;
        EditingChannel = index;
        EditingInvite = null;
        EditingDirect = null;
        Changed();
    }

    /// <summary>Opens the channel page with an invite's channel filled in, to be looked over and joined (or cancelled, see <see cref="FinishInvite"/>).</summary>
    public void OpenChannelInvite(ChannelConfig offered)
    {
        ArgumentNullException.ThrowIfNull(offered);
        FocusPositionSection = false;
        SettingsReturnTo = CurrentView == AppView.Settings ? SettingsReturnTo : CurrentView;
        CurrentView = AppView.Settings;
        SettingsPage = SettingsPage.Channel;
        EditingChannel = null;
        EditingDirect = null;
        InviteChannel = offered;
        EditingInvite = ++_lastInvite;
        Changed();
    }

    /// <summary>True while a change is announced that takes the place of the screen it left (a new channel's page, done): Back must not return there.</summary>
    public bool ReplacesStep { get; private set; }

    /// <summary>A channel was added on the new channel page: opens its thread. The caller drops its draft first.</summary>
    public void OpenAddedChannel(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ResetSettingsRoute();
        OpenThread = key;
        CurrentView = AppView.Conversations;
        ReplacesStep = true;
        try { Changed(); }
        finally { ReplacesStep = false; }
    }

    /// <summary>The invite was joined (its thread opens) or cancelled (null: back to where it was opened). The caller drops its draft first.</summary>
    public void FinishInvite(ConversationKey? joined)
    {
        if (EditingInvite is null) return;
        InviteChannel = null;
        var back = SettingsReturnTo ?? AppView.Conversations;
        ResetSettingsRoute();
        if (joined is not null) OpenThread = joined;
        CurrentView = joined is null ? back : AppView.Conversations;
        Changed();
    }

    /// <summary>
    /// Opens the settings page of the direct message thread with <paramref name="node"/> (only its history for now). Opened
    /// from the thread, it remembers the tab (Conversations, or Map with the chat docked) so <see cref="CloseSettingsPage"/>
    /// goes back there; the open thread is kept and shows again.
    /// </summary>
    public void OpenDirectSettings(uint node)
    {
        SettingsReturnTo = CurrentView == AppView.Settings ? SettingsReturnTo : CurrentView;
        CurrentView = AppView.Settings;
        SettingsPage = SettingsPage.Direct;
        EditingChannel = null;
        EditingInvite = null;
        EditingDirect = node;
        Changed();
    }

    /// <summary>Back from a channel editor, a direct message settings page or the channel list (one level up, or to the tab the page was opened from).</summary>
    public void CloseSettingsPage()
    {
        if (SettingsPage == SettingsPage.Root) return;
        if (SettingsPage is SettingsPage.Channel or SettingsPage.Direct && SettingsReturnTo is { } back)
        {
            ResetSettingsRoute();
            CurrentView = back;
        }
        else
        {
            SettingsPage = SettingsPage == SettingsPage.Channel ? SettingsPage.Channels : SettingsPage.Root;
            EditingChannel = null;
            EditingInvite = null;
            EditingDirect = null;
        }
        Changed();
    }

    private void ResetSettingsRoute()
    {
        SettingsPage = SettingsPage.Root;
        EditingChannel = null;
        EditingInvite = null;
        EditingDirect = null;
        SettingsReturnTo = null;
    }

    /// <summary>A Settings group the page should scroll to once it is shown (consumed by that group's accordion).</summary>
    public SettingsGroup? PendingSettingsFocus { get; private set; }

    /// <summary>Shows Settings with <paramref name="group"/> expanded and scrolled into view (header shortcuts).</summary>
    public void OpenSettingsGroup(SettingsGroup group)
    {
        _openSettingsGroups.Add(group);
        ResetSettingsRoute();
        CurrentView = AppView.Settings;
        PendingSettingsFocus = group;
        Changed();
    }

    /// <summary>True once if <paramref name="group"/> was asked to be scrolled to; the accordion then scrolls itself.</summary>
    public bool ConsumeSettingsFocus(SettingsGroup group)
    {
        if (PendingSettingsFocus != group) return false;
        PendingSettingsFocus = null;
        return true;
    }

    /// <summary>Closes the open thread if it is the named channel (it was removed).</summary>
    public void CloseConversationIfChannel(string name)
    {
        if (OpenThread?.Channel != name) return;
        OpenThread = null;
        Changed();
    }

    public void OpenConversation(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        OpenThread = key;
        CurrentView = AppView.Conversations;
        Changed();
    }

    /// <summary>Opens a thread without leaving the current tab (the chat docked on the Map tab).</summary>
    public void OpenConversationHere(ConversationKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Equals(OpenThread, key)) return;
        OpenThread = key;
        Changed();
    }

    /// <summary>Docks the conversations on the Map tab, or takes them off it.</summary>
    public void SetMapChatDocked(bool docked)
    {
        if (MapChatDocked == docked) return;
        MapChatDocked = docked;
        Changed();
    }

    /// <summary>Returns from a thread to the conversation list.</summary>
    public void CloseConversation()
    {
        if (OpenThread is null) return;
        OpenThread = null;
        Changed();
    }

    /// <summary>The node whose details the Nodes view shows (null = the list only). Kept across tab switches.</summary>
    public uint? SelectedNode { get; private set; }

    /// <summary>The thread's tab (Conversations, or Map with the chat docked) the node's details were opened from; null when they were opened elsewhere.</summary>
    public NodeReturn? NodeReturnTo { get; private set; }

    /// <summary>Opens a node's details in the Nodes view; Back goes to the node list.</summary>
    public void OpenNode(uint nodeNum)
    {
        _nodeAtPosition = null;
        NodeReturnTo = null;
        SelectedNode = nodeNum;
        CurrentView = AppView.Nodes;
        Changed();
    }

    /// <summary>
    /// Opens a node's details from the open thread (the sender line above a message was tapped): Back returns to the thread, which
    /// stays open. <paramref name="atPosition"/>: a location share was tapped, so the details open scrolled to the node's position.
    /// </summary>
    public void OpenNodeFromThread(uint nodeNum, bool atPosition = false)
    {
        if (CurrentView != AppView.Nodes) NodeReturnTo = new NodeReturn(CurrentView, SelectedNode);
        _nodeAtPosition = atPosition ? nodeNum : null;
        SelectedNode = nodeNum;
        CurrentView = AppView.Nodes;
        Changed();
    }

    private uint? _nodeAtPosition;

    /// <summary>
    /// Whether <paramref name="nodeNum"/>'s details were just opened to show its position (<see cref="OpenNodeFromThread"/>); asked
    /// once the details are on screen, and true only once.
    /// </summary>
    public bool TakeOpenAtPosition(uint nodeNum)
    {
        var wanted = _nodeAtPosition == nodeNum;
        _nodeAtPosition = null;
        return wanted;
    }

    /// <summary>Returns from a node's details to the node list, or to the thread they were opened from.</summary>
    public void CloseNode()
    {
        if (SelectedNode is null) return;
        _nodeAtPosition = null;
        SelectedNode = NodeReturnTo?.Node;
        if (NodeReturnTo is { } back) CurrentView = back.View;
        NodeReturnTo = null;
        Changed();
    }
}
