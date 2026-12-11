using Microsoft.JSInterop;

namespace RelayMessenger.Client.Interops;

/// <summary>Whether the page is in front, and a signal when that changes.</summary>
public interface IPageVisibility
{
    /// <summary>True while the page is visible (also before <see cref="StartAsync"/>).</summary>
    bool IsVisible { get; }

    /// <summary>Raised with the new state when the page is hidden or shown again.</summary>
    event Action<bool>? Changed;

    /// <summary>Starts listening (once; later calls do nothing) and reads the current state.</summary>
    Task StartAsync();
}

/// <summary>The browser's page visibility (<c>relayMessenger.ui.onVisibility</c> in <c>wwwroot/js/ui.js</c>).</summary>
public sealed class PageVisibilityInterop(IJSRuntime js) : IPageVisibility, IDisposable
{
    private DotNetObjectReference<PageVisibilityInterop>? _self;
    private Task? _start;

    public bool IsVisible { get; private set; } = true;

    public event Action<bool>? Changed;

    public Task StartAsync() => _start ??= StartCoreAsync();

    private async Task StartCoreAsync()
    {
        _self = DotNetObjectReference.Create(this);
        IsVisible = await js.InvokeAsync<bool>("relayMessenger.ui.onVisibility", _self);
    }

    [JSInvokable]
    public void OnVisibilityChanged(bool visible)
    {
        if (IsVisible == visible) return;
        IsVisible = visible;
        Changed?.Invoke(visible);
    }

    public void Dispose() => _self?.Dispose();
}
