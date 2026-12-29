using System.Text.Json;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Notifications;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The <c>NotificationAsk</c> popup's queue (docs/relay-services-plan.md §3), after <see cref="LocationSharingService"/>'s ask and
/// queued behind it. Asked once per chat, remembered per conversation (localStorage) whatever the answer; Allow turns that chat's
/// notifications on, Skip turns them off (muted).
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

    public void AskOnOpenDirect(string conversation, string title) => _ = QueueAsync(conversation, title);

    private async Task QueueAsync(string conversation, string title)
    {
        try
        {
            await LoadAsync().ConfigureAwait(false);
            if (!_notifications.IsAvailable || WasAsked(conversation)) return;
            // An approved DM, permission still to ask.
            if (_notifications.GetState(conversation).Availability != ChatNotificationAvailability.Enabled || _notifications.Permission != "default") return;
            lock (_gate)
            {
                if (_queue.Any(a => a.Conversation == conversation)) return;
                _queue.Enqueue(new NotificationAsk(conversation, title));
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
        // Straight from the tap: the permission request is the first call.
        var permission = _notifications.RequestPermissionAsync();
        await CloseAsync(ask).ConfigureAwait(false);
        await _notifications.SetMineAsync(ask.Conversation, true).ConfigureAwait(false);
        await permission.ConfigureAwait(false);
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
                set = new HashSet<string>(JsonSerializer.Deserialize<string[]>(json, AppJson.Plain) ?? []);
        }
        catch (Exception ex) when (ex is JsonException or Microsoft.JSInterop.JSException) { _ = ex; }
        lock (_gate) { _asked ??= set; }
    }

}
