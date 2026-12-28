using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Makes the browser's (and Android's) Back button step back through the app instead of leaving it. The app is one
/// page, so without this Back closes the installed PWA or returns to the browser's previous site.
/// <para>
/// Every in-app step (tab, conversation, node, settings screen; see <see cref="NavStep"/>) adds a browser history
/// entry. Back restores the step before it. An in-app back (e.g. the arrow in a thread) that lands on the previous
/// step goes back in the browser history too, so the two never drift apart. Back from the first step leaves the app,
/// as Android expects. A step may point at a channel or conversation that was removed since: it is shown without it, and passed
/// over when that leaves nothing new to show. Tapping a different nav tab is a step that keeps each tab's sub-screen; tapping the active tab
/// resets it to its base screen, which is also a step (see <see cref="AppNavigationState.SelectTab"/>).
/// </para>
/// <para>
/// It also keeps the current view for the tab (<see cref="SavedView"/>, session storage), so a page that is loaded again in
/// the same tab returns to it (<see cref="RestoreView"/>): a phone drops a background tab and reloads it when the browser
/// comes back, and the user must find the conversation they left, not the first screen.
/// </para>
/// </summary>
public sealed class BackNavigation : IAsyncDisposable
{
    private readonly AppNavigationState _nav;
    private readonly IBrowserHistory _history;
    private readonly ILogger _logger;
    private readonly List<NavStep> _steps = new();
    private DotNetObjectReference<BackNavigation>? _self;
    private bool _restoring;
    private NavStep? _saved; // the view kept by the page load before this one, until it is restored or given up
    private string? _kept;   // what the tab's storage holds now

    public BackNavigation(AppNavigationState nav, IBrowserHistory history, ILogger<BackNavigation>? logger = null)
    {
        _nav = nav ?? throw new ArgumentNullException(nameof(nav));
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>Whether a channel or conversation is still there. The shell sets it.</summary>
    public Func<ConversationKey, bool> ThreadExists { get; set; } = _ => true;

    /// <summary>Tests: how many steps Back can undo before it leaves the app.</summary>
    internal int Depth => Math.Max(0, _steps.Count - 1);

    /// <summary>Starts tracking (once, after the shell's first render). The current screen becomes the first step.</summary>
    public async Task StartAsync()
    {
        if (_self is not null) return;
        _self = DotNetObjectReference.Create(this);
        _steps.Add(_nav.Snapshot());
        _nav.OnChanged += OnNavigated;
        _nav.OnChanged += KeepView;
        try
        {
            _kept = await _history.StartAsync(_self).ConfigureAwait(false);
            if (SavedView.TryRead(_kept, out var saved)) _saved = saved;
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Browser history call failed.");
        }
    }

    /// <summary>
    /// Returns to the view this tab showed before its page was loaded again, once: the first screen becomes the step under it,
    /// so Back leads there. Not when the user has already gone somewhere, and not to a thread that no longer exists (then only
    /// its tab is restored). False when the view stays as it is.
    /// </summary>
    public bool RestoreView()
    {
        var saved = _saved;
        _saved = null;
        if (saved is null || _steps.Count != 1 || _nav.Snapshot() != _steps[0]) return false;
        saved = WithoutWhatIsGone(saved);
        if (saved == _steps[0]) return false;
        _nav.Restore(saved); // a navigation like any other: it adds the step and its history entry
        return _steps.Count > 1;
    }

    /// <summary>
    /// A link or a tapped notification says where to go: the view this tab showed before is given up, so that the ones the user goes to from here
    /// on are kept in its place.
    /// </summary>
    public void GiveUpKeptView() => _saved = null;

    // Every change of view is kept, also one that Back made. Not while the kept view still waits to be restored: a page
    // loaded twice in a row must not lose it to the first screen.
    private void KeepView()
    {
        if (_saved is not null) return;
        var view = SavedView.Write(_nav.Snapshot());
        if (view == _kept) return;
        _kept = view;
        _ = Safe(_history.KeepViewAsync(view));
    }

    // A step as it can be shown now: without a thread, a channel's editor or a DM's settings whose conversation was removed.
    private NavStep WithoutWhatIsGone(NavStep step)
    {
        if (step.Thread is { } thread && !ThreadExists(thread)) step = step with { Thread = null };
        if (step.EditingChannel is { } channel && !ThreadExists(ConversationKey.ForChannel(channel))) return SavedView.Kept(step);
        // A DM's settings without the DM make no screen: where they were opened from instead.
        if (step.EditingDirect is { } peer && !ThreadExists(ConversationKey.ForDirect(peer)))
            return step with { View = step.View == AppView.Settings ? step.SettingsReturnTo ?? AppView.Conversations : step.View, SettingsPage = SettingsPage.Root, EditingDirect = null, SettingsReturnTo = null };
        return step;
    }

    private void OnNavigated()
    {
        if (_restoring || _steps.Count == 0) return;
        var step = _nav.Snapshot();
        if (step == _steps[^1]) return; // nothing that Back would undo changed
        var current = _steps.Count - 1;
        var back = current;
        var shown = WithoutWhatIsGone(step);
        while (back > 0 && shown == WithoutWhatIsGone(_steps[back - 1])) back--;
        if (back < current)
        {
            // An in-app back to the previous step (or further, past steps that have nothing left to show): take the browser
            // back too, instead of adding an entry.
            _steps.RemoveRange(back + 1, current - back);
            _steps[back] = step;
            _ = Safe(_history.GoAsync(back - current));
            return;
        }
        if (_nav.ReplacesStep)
        {
            _steps[^1] = step; // a channel was added: the page it was made on is no step to go back to
            return;
        }
        _steps.Add(step);
        _ = Safe(_history.PushAsync(_steps.Count - 1));
    }

    /// <summary>A link reached the app while it was open (a tapped channel invite): its full address.</summary>
    public event Action<string>? LinkArrived;

    /// <summary>See <see cref="LinkArrived"/>.</summary>
    [JSInvokable]
    public void OnLink(string url) => LinkArrived?.Invoke(url);

    /// <summary>The browser moved to our history entry number <paramref name="depth"/> (Back, or Forward).</summary>
    [JSInvokable]
    public void OnPopState(int depth)
    {
        if (depth < 0 || _steps.Count == 0) return;
        var current = _steps.Count - 1;
        if (depth > current)
        {
            // Forward to a step we no longer hold (it was undone): stay where we are.
            _ = Safe(_history.GoAsync(current - depth));
            return;
        }
        if (depth == current) return;
        // Past the steps that would show what is on screen already, because what they were about is gone.
        var to = depth;
        var shown = WithoutWhatIsGone(_steps[current]);
        while (to > 0 && WithoutWhatIsGone(_steps[to]) == shown) to--;
        if (_nav.WouldLoseEdits(WithoutWhatIsGone(_steps[to])))
        {
            // Back from the channel editor with unsaved changes: stay (put the browser back on our entry) and ask first.
            // "Discard" then takes the same steps back, with the draft dropped.
            _ = Safe(_history.GoAsync(current - depth));
            _nav.RequestLeave(() =>
            {
                _ = Safe(_history.GoAsync(to - current));
                StepBack(to);
            });
            return;
        }
        if (to != depth) _ = Safe(_history.GoAsync(to - depth));
        StepBack(to);
    }

    private void StepBack(int to)
    {
        if (to >= _steps.Count) return;
        _steps.RemoveRange(to + 1, _steps.Count - to - 1);
        _restoring = true;
        try
        {
            _nav.Restore(WithoutWhatIsGone(_steps[^1]));
            _steps[^1] = _nav.Snapshot(); // not the step asked for when that was an answered invite
        }
        finally { _restoring = false; }
    }

    private async Task Safe(ValueTask call)
    {
        try { await call.ConfigureAwait(false); }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Browser history call failed.");
        }
    }

    public ValueTask DisposeAsync()
    {
        _nav.OnChanged -= OnNavigated;
        _nav.OnChanged -= KeepView;
        _self?.Dispose();
        _self = null;
        return ValueTask.CompletedTask;
    }
}
