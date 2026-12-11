using Microsoft.JSInterop;

namespace RelayMessenger.Client.Interops;

/// <summary>What the browser can do about notifications: <c>support</c> ok|none|insecure|ios-browser, <c>permission</c> default|granted|denied, <c>device</c> ios|android|desktop.</summary>
public sealed record NotificationEnv(string Support, string Permission, string Device);

/// <summary>One notification to show. <paramref name="Force"/> shows it even while the page is in front (the test notification).</summary>
public sealed record NotificationRequest(string Tag, string Title, string Body, string Conversation, bool Force = false);

/// <summary>The browser's web notifications (<c>relayMessenger.notifications</c> in <c>wwwroot/js/notifications.js</c>), shown through the service worker.</summary>
public interface INotificationInterop
{
    /// <summary>Support, permission and device. Never prompts, never throws.</summary>
    Task<NotificationEnv> ReadAsync();

    /// <summary>Asks for permission. Must be the first call made from a tap (the browser only prompts inside a user gesture).</summary>
    Task<string> RequestPermissionAsync();

    /// <summary><c>shown</c>, <c>visible</c> (page in front, nothing shown), <c>no-worker</c> or <c>error:&lt;message&gt;</c>. Never throws.</summary>
    Task<string> ShowAsync(NotificationRequest request);

    Task CloseAsync(string tag);

    Task CloseAllAsync();

    /// <summary>Calls <paramref name="onOpened"/> with the conversation id when a notification is tapped.</summary>
    Task ListenAsync(Func<string, Task> onOpened);
}

/// <summary>The browser's web notifications over <c>relayMessenger.notifications</c> (<c>wwwroot/js/notifications.js</c>).</summary>
public sealed class NotificationInterop(IJSRuntime js) : INotificationInterop, IAsyncDisposable
{
    private DotNetObjectReference<OpenedCallback>? _callbackRef;

    /// <summary>What <see cref="ReadAsync"/> reports when the script is missing or fails: nothing can be shown.</summary>
    private static readonly NotificationEnv Unsupported = new("none", "default", "desktop");

    public async Task<NotificationEnv> ReadAsync()
    {
        try
        {
            return await js.InvokeAsync<NotificationEnv>("relayMessenger.notifications.read") ?? Unsupported;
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
            return await js.InvokeAsync<string>("relayMessenger.notifications.request");
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            return "default";
        }
    }

    public async Task<string> ShowAsync(NotificationRequest request)
    {
        try
        {
            return await js.InvokeAsync<string>("relayMessenger.notifications.show", request);
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            return "error:" + ex.Message;
        }
    }

    public async Task CloseAsync(string tag)
    {
        try
        {
            await js.InvokeVoidAsync("relayMessenger.notifications.close", tag);
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
            // A notification that stays is harmless; nothing to do.
        }
    }

    public async Task CloseAllAsync()
    {
        try
        {
            await js.InvokeVoidAsync("relayMessenger.notifications.closeAll");
        }
        catch (Exception ex) when (IsJsFailure(ex))
        {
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
            await js.InvokeAsync<bool>("relayMessenger.notifications.listen", callback);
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
            await js.InvokeVoidAsync("relayMessenger.notifications.unlisten");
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
