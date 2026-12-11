using Microsoft.JSInterop;

namespace RelayMessenger.Client.Interops;

/// <summary>Where this tab stands with the one-active-tab lock (<c>wwwroot/js/tabLock.js</c>).</summary>
public enum TabState
{
    /// <summary>Not asked yet.</summary>
    Starting,
    /// <summary>This tab holds the lock: it is the node.</summary>
    Active,
    /// <summary>Another tab of this origin is the node: this tab was replaced by a newer one and waits (or takes over with "Use here").</summary>
    Waiting,
    /// <summary>The browser has no Web Locks (an insecure http origin other than localhost): the tab runs unguarded.</summary>
    Unsupported,
}

/// <summary>The one-active-tab lock. Callbacks: <c>OnActive()</c> on the object passed to <see cref="StartAsync"/>.</summary>
public interface ITabLock
{
    /// <summary>Takes the lock: free, or taken from the active tab (the newest tab wins); a tab that was itself just replaced queues instead and later gets <c>OnActive</c>.</summary>
    ValueTask<TabState> StartAsync<T>(DotNetObjectReference<T> callbacks) where T : class;

    /// <summary>Takes the lock from the active tab, which reloads into waiting. True once this tab holds it.</summary>
    ValueTask<bool> TakeOverAsync();
}

public sealed class TabLockInterop(IJSRuntime js) : ITabLock
{
    public async ValueTask<TabState> StartAsync<T>(DotNetObjectReference<T> callbacks) where T : class
        => Parse(await js.InvokeAsync<string>("relayMessenger.tabLock.start", callbacks));

    public ValueTask<bool> TakeOverAsync() => js.InvokeAsync<bool>("relayMessenger.tabLock.takeOver");

    public static TabState Parse(string? state) => state switch
    {
        "active" => TabState.Active,
        "waiting" => TabState.Waiting,
        "unsupported" => TabState.Unsupported,
        _ => throw new InvalidOperationException($"Unknown tab lock state '{state}'."),
    };
}
