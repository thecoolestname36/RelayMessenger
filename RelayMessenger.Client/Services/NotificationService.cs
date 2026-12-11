using System.Text.Json;
using RelayMessenger.Client.Interops;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Local notifications for new messages while the page is not in front (docs/web-notifications-plan.md). Client only:
/// nothing is published and nothing reaches the relay or a radio. The running page shows each notification itself (through
/// the service worker), so nothing arrives once the browser or phone pauses the page.
/// </summary>
public sealed class NotificationService : IDisposable
{
    public const string StorageKey = "notify_prefs";

    /// <summary>A message older than this on the relay's clock never notifies (a DM held for its sender's key can be released much later as live).</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    /// <summary>Tag of the notification shown when the switch is turned on.</summary>
    internal const string TestTag = "relay-test";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // Saved in localStorage (a browser preference, never mesh data). Enabled is saved only once the switch really worked.
    private sealed record StoredPrefs(bool Enabled = false, bool ShowText = true);

    private readonly INotificationInterop _interop;
    private readonly MessageRouterService _router;
    private readonly ConversationService _conversations;
    private readonly ChannelService _channels;
    private readonly IPageVisibility _visibility;
    private readonly IStorageInterop _storage;
    private readonly AppNavigationState _nav;
    private readonly ILogger<NotificationService> _logger;

    // Tags of the notifications this page has shown and not closed: one per conversation.
    private readonly HashSet<string> _tags = [];
    private readonly object _gate = new();
    private Task? _loadTask;
    // Counts starts and stops, so a start that was overtaken (switched off meanwhile) does not go on.
    private int _run;
    private bool _starting, _blockedBeforeStart;
    // The user asked the browser for permission since the page loaded: a closed or refused question then shows as such.
    private bool _requested;
    private bool _savedEnabled;

    public NotificationService(INotificationInterop interop, MessageRouterService router, ConversationService conversations,
        ChannelService channels, IPageVisibility visibility, IStorageInterop storage, AppNavigationState nav,
        ILogger<NotificationService> logger)
    {
        _interop = interop;
        _router = router;
        _conversations = conversations;
        _channels = channels;
        _visibility = visibility;
        _storage = storage;
        _nav = nav;
        _logger = logger;
        // Subscribed once, here: the events are harmless while the switch is off (every handler checks it).
        _router.OnIncomingText += OnIncomingText;
        _conversations.ConversationRead += OnConversationRead;
        _conversations.ConversationRemoved += OnConversationRemoved;
        _conversations.AllRemoved += OnAllRemoved;
        _visibility.Changed += OnVisibilityChanged;
    }

    public bool IsLoaded { get; private set; }
    public bool IsOn { get; private set; }
    public bool ShowText { get; private set; } = true;
    public string Permission { get; private set; } = "default";
    public string Device { get; private set; } = "desktop";
    public NotificationAvailability Availability { get; private set; } = NotificationAvailability.Available;
    public string? LastError { get; private set; }

    /// <summary>The browser blocks notifications for this site and the switch is on or was tried (its steps show under the switch).</summary>
    public bool IsBlocked => Availability == NotificationAvailability.Available && Permission == "denied" && (IsOn || _requested);

    /// <summary>Whether the steps for a blocked site show: also while a new try is under way, so a retry does not move the page.</summary>
    public bool ShowBlockedSteps => IsBlocked || _starting && _blockedBeforeStart;

    /// <summary>Whether notifications work: the colour of the switch and of the bell.</summary>
    public NotificationSignal Signal
    {
        get
        {
            if (Availability != NotificationAvailability.Available) return NotificationSignal.Off;
            if (_starting) return NotificationSignal.Looking;
            if (LastError is not null) return NotificationSignal.Problem;
            if (IsOn) return Permission == "granted" ? NotificationSignal.Working : NotificationSignal.Problem;
            return _requested && Permission != "granted" ? NotificationSignal.Problem : NotificationSignal.Off;
        }
    }

    public string Note => NotificationHelp.Note(IsOn, _starting, Permission, _requested, Device, LastError);
    public string Summary => NotificationHelp.Summary(IsOn, _starting, Permission, _requested, Availability, LastError);
    public string Footer => NotificationHelp.Footer(Device);
    public string UnavailableText => NotificationHelp.UnavailableText(Availability);

    public event Action? OnChanged;

    /// <summary>Reads support and permission and the saved choice. Never asks for permission and never shows anything.</summary>
    public Task LoadAsync() => _loadTask ??= LoadCoreAsync();

    private async Task LoadCoreAsync()
    {
        try
        {
            var enabled = false;
            try
            {
                if (await _storage.GetItemAsync(StorageKey).ConfigureAwait(false) is { Length: > 0 } json
                    && JsonSerializer.Deserialize<StoredPrefs>(json, JsonOptions) is { } prefs)
                    (enabled, ShowText) = (prefs.Enabled, prefs.ShowText);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "The saved notification choice was unreadable; using the defaults");
            }
            _savedEnabled = enabled;
            await ReadEnvAsync().ConfigureAwait(false);
            // Saved "on" resumes without a question: a prompt must come from a tap, never from a load.
            IsOn = enabled && Availability == NotificationAvailability.Available;
            try { await _visibility.StartAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Page visibility did not start"); }
        }
        finally
        {
            IsLoaded = true;
            Raise();
        }
    }

    /// <summary>Applies support, permission and device from the browser. Returns false when it could not be read.</summary>
    private async Task<bool> ReadEnvAsync()
    {
        NotificationEnv env;
        try { env = await _interop.ReadAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Reading the notification support failed");
            return false;
        }
        if (env is null) return false;
        Availability = env.Support switch
        {
            "ok" => NotificationAvailability.Available,
            "insecure" => NotificationAvailability.Insecure,
            "ios-browser" => NotificationAvailability.IosBrowser,
            _ => NotificationAvailability.NoSupport,
        };
        Permission = NormalizePermission(env.Permission);
        Device = env.Device is "ios" or "android" ? env.Device : "desktop";
        return true;
    }

    private static string NormalizePermission(string? permission) => permission is "granted" or "denied" ? permission : "default";

    /// <summary>
    /// Switch on (from a tap): asks the browser for permission before anything else is awaited, so the prompt is raised inside the
    /// user gesture (iOS Safari and installed apps insist on it), then shows a test notification. Only when that went out is "on"
    /// saved. A refusal or failure leaves it off, with the reason. Never throws.
    /// </summary>
    public async Task StartAsync()
    {
        if (Availability != NotificationAvailability.Available) return;
        var run = ++_run;
        if (!_starting) _blockedBeforeStart = IsBlocked;
        _starting = true;
        IsOn = true;
        LastError = null;
        Raise();

        string answer;
        try { answer = await _interop.RequestPermissionAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (run == _run) Fail(ex.Message);
            return;
        }
        if (run != _run) return; // switched off or started anew meanwhile
        _requested = true;
        Permission = NormalizePermission(answer);
        if (Permission != "granted")
        {
            // Closed or refused: off again, the note says which.
            (_starting, IsOn) = (false, false);
            Raise();
            return;
        }

        string result;
        try
        {
            result = await _interop.ShowAsync(new NotificationRequest(TestTag, "Relay Messenger",
                "Notifications are on. You'll get them while the app is running.", "", Force: true)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (run == _run) Fail(ex.Message);
            return;
        }
        if (run != _run) return;
        if (result != "shown")
        {
            Fail(NotificationHelp.ShowFailure(result));
            return;
        }

        _starting = false;
        _savedEnabled = true;
        Raise();
        await SaveAsync().ConfigureAwait(false);
    }

    // The start did not work: off again, red, with the reason, to be tried anew.
    private void Fail(string reason)
    {
        _logger.LogDebug("Notifications could not be switched on: {Reason}", reason);
        (_starting, IsOn) = (false, false);
        LastError = reason;
        Raise();
    }

    /// <summary>Switch off: saved, and every notification this page showed is closed.</summary>
    public async Task StopAsync()
    {
        _run++;
        (_starting, IsOn) = (false, false);
        LastError = null;
        _savedEnabled = false;
        Raise();
        await SaveAsync().ConfigureAwait(false);
        await CloseAllTagsAsync().ConfigureAwait(false);
    }

    /// <summary>"Show message text": acts on tap and is saved at once.</summary>
    public async Task SetShowTextAsync(bool showText)
    {
        if (ShowText == showText) return;
        ShowText = showText;
        Raise();
        await SaveAsync().ConfigureAwait(false);
    }

    private async Task SaveAsync()
    {
        try { await _storage.SetItemAsync(StorageKey, JsonSerializer.Serialize(new StoredPrefs(_savedEnabled, ShowText))).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the notification choice failed"); }
    }

    /// <summary>Reads the permission again (load, page back in front): the user may have changed it in the browser's settings.</summary>
    public async Task RefreshPermissionAsync()
    {
        if (_starting) return; // the answer to the question in front of the user is about to arrive
        var (availability, permission, device) = (Availability, Permission, Device);
        if (!await ReadEnvAsync().ConfigureAwait(false)) return;
        if (availability != Availability || permission != Permission || device != Device) Raise();
    }

    /// <summary>A notification was tapped: opens its conversation. An id that names nothing we have opens nothing.</summary>
    public Task OnOpenedAsync(string conversationId)
    {
        if (conversationId is null || MessageTombstones.KeyOf(conversationId) is not { } key) return Task.CompletedTask;
        if (key.Channel is { } channel && _channels.Find(channel) is null) return Task.CompletedTask;
        // The worker closed the notification itself.
        lock (_gate) { _tags.Remove(conversationId); }
        _nav.OpenConversation(key);
        return Task.CompletedTask;
    }

    private void OnIncomingText(ChatMessage message) => _ = OnIncomingAsync(message);

    /// <summary>A live incoming text (<see cref="MessageRouterService.OnIncomingText"/>); internal for tests. Never throws.</summary>
    internal async Task OnIncomingAsync(ChatMessage message)
    {
        try
        {
            if (!ShouldNotify(message)) return;
            var tag = MessageTombstones.ConversationId(message);
            // The same tag replaces the conversation's earlier notification (the page's renotify alerts again).
            var result = await _interop.ShowAsync(new NotificationRequest(tag, NotificationText.Title(message), NotificationText.Body(message, ShowText), tag)).ConfigureAwait(false);
            if (result != "shown") return;
            if (!IsOn)
            {
                // Switched off while it was being shown: it must not stay.
                await _interop.CloseAsync(tag).ConfigureAwait(false);
                return;
            }
            lock (_gate) { _tags.Add(tag); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Showing a notification failed");
        }
    }

    private bool ShouldNotify(ChatMessage message)
    {
        if (message.IsOutgoing) return false; // ours, from another device
        if (!IsOn || Permission != "granted") return false;
        if (_visibility.IsVisible) return false; // only a page out of sight notifies
        if (!IsRecent(message)) return false;
        // A DM always notifies; a channel only while its own switch is on (one that was removed is gone).
        return message.IsDirect || _channels.Find(message.Channel) is { Notify: true };
    }

    // The message reached the relay less than MaxAge ago (our clock is never used: it may be wrong).
    private bool IsRecent(ChatMessage message)
    {
        var sentMs = message.RelayMs ?? new DateTimeOffset(DateTime.SpecifyKind(message.TimestampUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var nowMs = new DateTimeOffset(DateTime.SpecifyKind(_router.RelayNowUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        return nowMs - sentMs < MaxAge.TotalMilliseconds;
    }

    // ---- Clearing ----

    private void OnConversationRead(ConversationKey key)
    {
        // Read markers also move while the page is hidden (an open thread syncs); only a page in front means someone saw it.
        if (_visibility.IsVisible) _ = CloseTagAsync(MessageTombstones.ConversationId(key));
    }

    private void OnConversationRemoved(ConversationKey key) => _ = CloseTagAsync(MessageTombstones.ConversationId(key));

    private void OnAllRemoved() => _ = CloseAllTagsAsync();

    private void OnVisibilityChanged(bool visible)
    {
        if (!visible) return;
        // Back in front: the open thread counts as seen, but only while it is on screen (OpenThread stays set under another tab).
        var onScreen = _nav.CurrentView == AppView.Conversations || _nav.CurrentView == AppView.Map && _nav.MapChatDocked;
        if (onScreen && _nav.OpenThread is { } thread) _ = CloseTagAsync(MessageTombstones.ConversationId(thread));
    }

    // The interop call starts before the first await, so a caller that does not wait still has it made.
    private async Task CloseTagAsync(string tag)
    {
        lock (_gate) { if (!_tags.Remove(tag)) return; }
        try { await _interop.CloseAsync(tag).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Closing a notification failed"); }
    }

    private async Task CloseAllTagsAsync()
    {
        lock (_gate) { _tags.Clear(); }
        try { await _interop.CloseAllAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Closing the notifications failed"); }
    }

    private void Raise() => OnChanged?.Invoke();

    public void Dispose()
    {
        _router.OnIncomingText -= OnIncomingText;
        _conversations.ConversationRead -= OnConversationRead;
        _conversations.ConversationRemoved -= OnConversationRemoved;
        _conversations.AllRemoved -= OnAllRemoved;
        _visibility.Changed -= OnVisibilityChanged;
    }
}
