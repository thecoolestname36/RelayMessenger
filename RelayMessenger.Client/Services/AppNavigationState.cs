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

/// <summary>The collapsible groups on the Settings page.</summary>
public enum SettingsGroup
{
    User,
    Security,
    Channels,
    Position,
    History,
    NodeDatabase,
}

/// <summary>Which screen the Settings tab shows: the accordion page, or the channel list / editor under it.</summary>
public enum SettingsPage
{
    Root,
    Channels,
    Channel,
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

/// <summary>One step of in-app navigation, for the browser's Back button (<see cref="BackNavigation"/>).</summary>
public sealed record NavStep(AppView View, ConversationKey? Thread, uint? Node, SettingsPage SettingsPage, int? EditingChannel, AppView? SettingsReturnTo);

/// <summary>
/// UI navigation state shared by the shell and its views (scoped = one per browser tab).
/// Views call <see cref="Navigate"/>, <see cref="OpenConversation"/> or <see cref="ShowOnMap"/> to
/// cross-link (e.g. Nodes → "Message" opens a DM thread in Conversations).
/// </summary>
public sealed class AppNavigationState
{
    public AppView CurrentView { get; private set; } = AppView.Conversations;

    /// <summary>The open conversation thread in the Conversations view; null shows the conversation list.</summary>
    public ConversationKey? OpenThread { get; private set; }

    /// <summary>A node the Map view should center on next time it is shown (consumed by the Map view).</summary>
    public uint? MapFocusNode { get; private set; }

    /// <summary>
    /// Settings groups whose accordion is expanded. None at first, so Settings opens as a tidy list; the header's profile and
    /// location buttons expand one (<see cref="OpenSettingsGroup"/>). Kept across tab switches; tapping the active Settings
    /// tab collapses them all again.
    /// </summary>
    private readonly HashSet<SettingsGroup> _openSettingsGroups = [];

    /// <summary>The screen the Settings tab shows. Kept when another tab is selected; tapping the active Settings tab resets it to <see cref="SettingsPage.Root"/>.</summary>
    public SettingsPage SettingsPage { get; private set; } = SettingsPage.Root;

    /// <summary>Index of the channel being edited on <see cref="SettingsPage.Channel"/>; null means a new channel.</summary>
    public int? EditingChannel { get; private set; }

    /// <summary>The tab a channel editor was opened from (e.g. Conversations); Back returns there. Null when opened from the channel list.</summary>
    public AppView? SettingsReturnTo { get; private set; }

    /// <summary>
    /// The Map tab shows the conversations beside the map (stacked on phones, side by side on wide screens). The choice
    /// itself is saved by <see cref="MapChatDock"/>; it lives here so a tap on the active Map tab knows what to reset.
    /// </summary>
    public bool MapChatDocked { get; private set; }

    public event Action? OnChanged;

    /// <summary>Where the user is now: tab, open thread, selected node and settings screen.</summary>
    public NavStep Snapshot() => new(CurrentView, OpenThread, SelectedNode, SettingsPage, EditingChannel, SettingsReturnTo);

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
           && (to.View != AppView.Settings || to.SettingsPage != from.SettingsPage || to.EditingChannel != from.EditingChannel)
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
    }

    // Every in-app change ends here: one that would leave the editor's unsaved changes is held (the screen stays)
    // until the user answers "Discard changes?".
    private void Changed()
    {
        var now = Snapshot();
        if (_shown is { } shown && LeavesDirtyEditor(shown, now))
        {
            SetStep(shown);
            // The change set some side state before it got here (a node to focus on the map, a settings group to scroll to):
            // it is set aside while the change is held and comes back only if the user discards.
            var (mapFocus, settingsFocus, positionFocus) = (MapFocusNode, PendingSettingsFocus, FocusPositionSection);
            MapFocusNode = null;
            PendingSettingsFocus = null;
            FocusPositionSection = false;
            _pendingLeave = () =>
            {
                (MapFocusNode, PendingSettingsFocus, FocusPositionSection) = (mapFocus, settingsFocus, positionFocus);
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

    /// <summary>
    /// Cross-link to a tab (no tap on the nav bar): shows it and keeps whatever sub-screen it had.
    /// </summary>
    public void Navigate(AppView view)
    {
        if (CurrentView == view) return;
        CurrentView = view;
        Changed();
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
                changed = true;
                break;
            case AppView.Settings when SettingsPage != SettingsPage.Root || EditingChannel is not null || SettingsReturnTo is not null || _openSettingsGroups.Count > 0:
                ResetSettingsRoute();
                _openSettingsGroups.Clear();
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
        Changed();
    }

    /// <summary>Back from a channel editor or the channel list (one level up, or to the tab the editor was opened from).</summary>
    public void CloseSettingsPage()
    {
        if (SettingsPage == SettingsPage.Root) return;
        if (SettingsPage == SettingsPage.Channel && SettingsReturnTo is { } back)
        {
            ResetSettingsRoute();
            CurrentView = back;
        }
        else
        {
            SettingsPage = SettingsPage == SettingsPage.Channel ? SettingsPage.Channels : SettingsPage.Root;
            EditingChannel = null;
        }
        Changed();
    }

    private void ResetSettingsRoute()
    {
        SettingsPage = SettingsPage.Root;
        EditingChannel = null;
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

    /// <summary>Opens a node's details in the Nodes view.</summary>
    public void OpenNode(uint nodeNum)
    {
        SelectedNode = nodeNum;
        CurrentView = AppView.Nodes;
        Changed();
    }

    /// <summary>Returns from a node's details to the node list.</summary>
    public void CloseNode()
    {
        if (SelectedNode is null) return;
        SelectedNode = null;
        Changed();
    }

    public void ShowOnMap(uint nodeNum)
    {
        MapFocusNode = nodeNum;
        CurrentView = AppView.Map;
        Changed();
    }

    /// <summary>Called by the Map view once it has centered on <see cref="MapFocusNode"/>.</summary>
    public uint? ConsumeMapFocus()
    {
        var n = MapFocusNode;
        MapFocusNode = null;
        return n;
    }
}
