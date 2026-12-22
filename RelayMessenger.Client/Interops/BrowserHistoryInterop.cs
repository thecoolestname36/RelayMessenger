using Microsoft.JSInterop;
using RelayMessenger.Client.Services;

namespace RelayMessenger.Client.Interops;

/// <summary>The browser history calls <see cref="BackNavigation"/> needs (<c>wwwroot/js/history.js</c>).</summary>
public interface IBrowserHistory
{
    /// <summary>
    /// Marks the current entry as step 0 and reports Back/Forward to <c>OnPopState</c>. Returns the view this tab kept before
    /// its page was loaded again (<see cref="KeepViewAsync"/>), or null.
    /// </summary>
    ValueTask<string?> StartAsync(DotNetObjectReference<BackNavigation> callbacks);

    /// <summary>Keeps <paramref name="view"/> (<see cref="SavedView"/>) in this tab's session storage, for the next load of the page.</summary>
    ValueTask KeepViewAsync(string view);

    /// <summary>Adds a history entry for step <paramref name="depth"/>.</summary>
    ValueTask PushAsync(int depth);

    /// <summary>Goes back one entry without reporting it (the app has already moved back).</summary>
    ValueTask BackAsync();

    /// <summary>Moves <paramref name="delta"/> entries without reporting it.</summary>
    ValueTask GoAsync(int delta);
}

public sealed class BrowserHistoryInterop(IJSRuntime js) : IBrowserHistory
{
    public ValueTask<string?> StartAsync(DotNetObjectReference<BackNavigation> callbacks) => js.InvokeAsync<string?>("relayMessenger.history.start", callbacks);
    public ValueTask KeepViewAsync(string view) => js.InvokeVoidAsync("relayMessenger.history.keep", view);
    public ValueTask PushAsync(int depth) => js.InvokeVoidAsync("relayMessenger.history.push", depth);
    public ValueTask BackAsync() => js.InvokeVoidAsync("relayMessenger.history.go", -1);
    public ValueTask GoAsync(int delta) => js.InvokeVoidAsync("relayMessenger.history.go", delta);
}
