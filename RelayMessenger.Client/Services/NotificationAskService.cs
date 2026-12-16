using System.Text.Json;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The <c>NotificationAsk</c> popup's queue (docs/relay-services-plan.md §3), after <see cref="LocationSharingService"/>'s ask and
/// queued behind it. Asked once per chat, remembered per conversation (localStorage) whatever the answer; Skip turns that
/// chat's notifications off (DM: muted, channel: <c>Notify</c> saved off). Permission already granted and nothing else needed
/// = no popup.
/// </summary>
public sealed class NotificationAskService : INotificationAskService
{
    /// <summary>localStorage: JSON array of the conversations already asked.</summary>
    public const string AskedKey = "notify_asked";

    private readonly IChatNotifications _notifications;
    private readonly Func<bool> _locationAsking;
    private readonly IStorageInterop _storage;
    private readonly object _gate = new();
    private readonly Queue<NotificationAsk> _queue = new();
    private HashSet<string>? _asked;

    /// <param name="locationAsking">The location ask (<c>LocationSharingService.AskFor</c>) is open: this popup waits for it to close.</param>
    /// <param name="onLocationChanged">Registers a handler for the location service's changes (<c>OnChanged</c>), so this popup shows when its ask closes.</param>
    public NotificationAskService(IChatNotifications notifications, Func<bool> locationAsking, Action<Action> onLocationChanged, IStorageInterop storage)
    {
        _notifications = notifications;
        _locationAsking = locationAsking;
        _storage = storage;
        onLocationChanged(Raise);
    }

    public NotificationAsk? Current
    {
        get
        {
            if (_locationAsking()) return null;
            lock (_gate) return _queue.TryPeek(out var ask) ? ask : null;
        }
    }

    public event Action? OnChanged;

    private void Raise() => OnChanged?.Invoke();

    public bool WasAsked(string conversation)
    {
        lock (_gate) return _asked?.Contains(conversation) ?? false;
    }

    public void AskAfterJoin(string conversation, string title) => _ = QueueAsync(conversation, title, onOpen: false);

    public void AskOnOpenDirect(string conversation, string title) => _ = QueueAsync(conversation, title, onOpen: true);

    private async Task QueueAsync(string conversation, string title, bool onOpen)
    {
        try
        {
            await LoadAsync().ConfigureAwait(false);
            if (!_notifications.IsAvailable || WasAsked(conversation)) return;
            // A chat just joined is not in the last statuses yet: without asking, an enabled one would look like it needs the admin.
            if (!onOpen && !await _notifications.UpdateStateAsync(conversation).ConfigureAwait(false)) return;
            var state = _notifications.GetState(conversation);
            if (state.Availability is ChatNotificationAvailability.Hidden or ChatNotificationAvailability.Offline
                or ChatNotificationAvailability.Unencrypted or ChatNotificationAvailability.Blocked) return;
            var enabled = state.Availability == ChatNotificationAvailability.Enabled;
            if (onOpen && (!enabled || _notifications.Permission != "default")) return; // a push-enabled DM, permission still to ask
            // Permission granted and nothing else needed: just register, no popup.
            if (enabled && _notifications.Permission == "granted") { await _notifications.RequestPermissionAsync().ConfigureAwait(false); return; }
            var askAdmin = state.Availability == ChatNotificationAvailability.NeedsTrust;
            var keyUpload = !enabled && state.ShowsKeyNotice;
            lock (_gate)
            {
                if (_queue.Any(a => a.Conversation == conversation)) return;
                _queue.Enqueue(new NotificationAsk(conversation, title, askAdmin ? NotificationAskAction.AskAdmin : NotificationAskAction.Allow, keyUpload));
            }
            Raise();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _ = ex; }
    }

    public async Task AllowAsync()
    {
        NotificationAsk? ask;
        lock (_gate) { ask = _queue.TryPeek(out var a) ? a : null; }
        if (ask is null) return;
        // Straight from the tap: the permission request is the first call (asking the admin makes it itself).
        if (ask.Action == NotificationAskAction.AskAdmin)
        {
            var asking = _notifications.AskAdminAsync(ask.Conversation);
            await CloseAsync(ask).ConfigureAwait(false);
            await asking.ConfigureAwait(false);
            return;
        }
        var permission = _notifications.RequestPermissionAsync();
        await CloseAsync(ask).ConfigureAwait(false);
        await permission.ConfigureAwait(false);
        if (_notifications.GetState(ask.Conversation).Availability == ChatNotificationAvailability.CanEnable)
            await _notifications.EnableAsync(ask.Conversation).ConfigureAwait(false);
    }

    public async Task SkipAsync()
    {
        NotificationAsk? ask;
        lock (_gate) { ask = _queue.TryPeek(out var a) ? a : null; }
        if (ask is null) return;
        await CloseAsync(ask).ConfigureAwait(false);
        await _notifications.SetMineAsync(ask.Conversation, false).ConfigureAwait(false);
    }

    // Remembered whatever the answer, then the next one shows.
    private async Task CloseAsync(NotificationAsk ask)
    {
        string[] asked;
        lock (_gate)
        {
            if (_queue.TryPeek(out var head) && head == ask) _queue.Dequeue();
            (_asked ??= []).Add(ask.Conversation);
            asked = _asked.ToArray();
        }
        Raise();
        try { await _storage.SetItemAsync(AskedKey, JsonSerializer.Serialize(asked)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _ = ex; }
    }

    private async Task LoadAsync()
    {
        lock (_gate) { if (_asked is not null) return; }
        HashSet<string> set = [];
        try
        {
            if (await _storage.GetItemAsync(AskedKey).ConfigureAwait(false) is { Length: > 0 } json)
                set = new HashSet<string>(JsonSerializer.Deserialize<string[]>(json) ?? []);
        }
        catch (Exception ex) when (ex is JsonException or Microsoft.JSInterop.JSException) { _ = ex; }
        lock (_gate) { _asked ??= set; }
    }

}
