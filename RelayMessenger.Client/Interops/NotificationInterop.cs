using Microsoft.JSInterop;

namespace RelayMessenger.Client.Interops;

/// <summary>
/// What the browser can do about push notifications: <c>supported</c> (secure context with Notification, a service worker and
/// PushManager), <c>permission</c> default|granted|denied, <c>device</c> ios|android|desktop.
/// </summary>
public sealed record NotificationEnv(bool Supported, string Permission, string Device);

/// <summary>This browser's push subscription; <paramref name="P256dh"/> and <paramref name="Auth"/> are base64url.</summary>
public sealed record PushSubscriptionInfo(string Endpoint, string P256dh, string Auth);

/// <summary>The browser's notification and push support (<c>relayMessenger.notifications</c> in <c>wwwroot/js/notifications.js</c>).</summary>
public interface INotificationInterop
{
    /// <summary>Support, permission and device. Never prompts, never throws.</summary>
    Task<NotificationEnv> ReadAsync();

    /// <summary>Asks for permission. Must be the first call made from a tap (the browser only prompts inside a user gesture).</summary>
    Task<string> RequestPermissionAsync();

    /// <summary>The push subscription for this VAPID public key, made if there is none; null when the browser can't. Never throws.</summary>
    Task<PushSubscriptionInfo?> SubscribeAsync(string vapidPublicKey);

    /// <summary>The push subscription there is now, or null. Never makes one, never throws.</summary>
    Task<PushSubscriptionInfo?> GetSubscriptionAsync();

    /// <summary>Drops the push subscription. Never throws.</summary>
    Task UnsubscribeAsync();

    /// <summary>Calls <paramref name="onOpened"/> with the conversation id when a notification is tapped.</summary>
    Task ListenAsync(Func<string, Task> onOpened);

    /// <summary>
    /// Closes the notifications shown for <paramref name="conversation"/> (<c>c:Name</c> or <c>d:node</c>), only while the page is
    /// on screen. Never throws.
    /// </summary>
    Task CloseShownAsync(string conversation);
}

public sealed class NotificationInterop(IJSRuntime js) : INotificationInterop, IAsyncDisposable
{
    // A push service that never answers must not hold up later registrations.
    private static readonly TimeSpan SubscribeTimeout = TimeSpan.FromSeconds(30);

    private readonly IJSRuntime _js = js;
    private DotNetObjectReference<OpenedCallback>? _callbackRef;

    /// <summary>What <see cref="ReadAsync"/> reports when the script is missing or fails: no notifications.</summary>
    private static readonly NotificationEnv Unsupported = new(false, "default", "desktop");

    public async Task<NotificationEnv> ReadAsync()
    {
        try
        {
            return await _js.InvokeAsync<NotificationEnv>("relayMessenger.notifications.read") ?? Unsupported;
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            return Unsupported;
        }
    }

    // An async method runs up to its first await on the caller's stack, so the JS call is made before anything is awaited,
    // inside the user's tap (the browser only prompts then). Keep it that way: nothing may be awaited before it.
    public async Task<string> RequestPermissionAsync()
    {
        try
        {
            return await _js.InvokeAsync<string>("relayMessenger.notifications.request");
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            return "default";
        }
    }

    public async Task<PushSubscriptionInfo?> SubscribeAsync(string vapidPublicKey)
    {
        using var timeout = new CancellationTokenSource(SubscribeTimeout);
        try
        {
            return await _js.InvokeAsync<PushSubscriptionInfo?>("relayMessenger.notifications.subscribe", timeout.Token, [vapidPublicKey]);
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            return null;
        }
    }

    public async Task<PushSubscriptionInfo?> GetSubscriptionAsync()
    {
        try
        {
            return await _js.InvokeAsync<PushSubscriptionInfo?>("relayMessenger.notifications.subscription");
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            return null;
        }
    }

    public async Task UnsubscribeAsync()
    {
        try
        {
            await _js.InvokeVoidAsync("relayMessenger.notifications.unsubscribe");
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            // The service drops an endpoint the push service no longer knows; nothing to do here.
        }
    }

    public async Task CloseShownAsync(string conversation)
    {
        try
        {
            await _js.InvokeAsync<int>("relayMessenger.notifications.closeFor", conversation);
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            // Nothing closed: the phone keeps the notification until it is tapped or swiped away.
        }
    }

    public async Task ListenAsync(Func<string, Task> onOpened)
    {
        ArgumentNullException.ThrowIfNull(onOpened);
        var callback = DotNetObjectReference.Create(new OpenedCallback(onOpened));
        var previous = Interlocked.Exchange(ref _callbackRef, callback);
        try
        {
            // JS replaces its earlier listener, so the old reference is never called again.
            await _js.InvokeAsync<bool>("relayMessenger.notifications.listen", callback);
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            // Without the listener a tap still focuses the app; it just can't open the conversation.
        }
        previous?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        var callback = Interlocked.Exchange(ref _callbackRef, null);
        if (callback is null) return;
        try
        {
            await _js.InvokeVoidAsync("relayMessenger.notifications.unlisten");
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            // The page is already gone.
        }
        callback.Dispose();
    }

    private static bool IsJsFailure(Exception ex) =>
        ex is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException or System.Text.Json.JsonException;

    private sealed class OpenedCallback(Func<string, Task> onOpened)
    {
        [JSInvokable]
        public Task OnNotificationOpened(string id) => onOpened(id);
    }
}
