using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using RelayMessenger.Client.Services;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Interops;

/// <summary>What the node-details mini map draws (serialized camelCase for <c>miniMap.js</c>).</summary>
/// <param name="RadiusMeters">The circle the node could be in when it shares an approximate position; null for an exact one.</param>
public sealed record MiniMapView(uint Id, string ShortName, bool IsMe, double Latitude, double Longitude, double? RadiusMeters)
{
    /// <summary>The view for a node's last known position; null when there is none (no map is shown then).</summary>
    public static MiniMapView? From(uint id, string shortName, bool isMe, NodeStateModel? position)
    {
        // (0,0) is "no fix", as everywhere else in the app.
        if (position is null || (position.Latitude == 0 && position.Longitude == 0)) return null;
        return new MiniMapView(id, shortName, isMe, position.Latitude, position.Longitude,
            MapOverlayBuilder.PrecisionRadiusMeters(position.PrecisionBits));
    }

    /// <summary>"350 m NE" from our current fix to the node; null without a fix, or for our own node.</summary>
    public string? DistanceFrom(OwnFix? own)
    {
        if (own is null || IsMe) return null;
        var (km, bearing) = GeoFormat.Between(own.Latitude, own.Longitude, Latitude, Longitude);
        return GeoFormat.Distance(km, bearing);
    }
}

/// <summary>
/// Wraps <c>wwwroot/js/miniMap.js</c>: one small non-interactive map. One instance per <c>NodeMiniMap</c>, disposed with
/// it (that removes the map and gives back its WebGL context). JS failures are logged, never thrown.
/// </summary>
public sealed class MiniMapInterop : IAsyncDisposable
{
    private readonly IJSRuntime _js;
    private readonly ILogger<MiniMapInterop> _logger;
    private readonly MapOptions _options;
    private DotNetObjectReference<MiniMapInterop>? _selfRef;
    private IJSObjectReference? _module;
    private bool _disposed;

    public MiniMapInterop(IJSRuntime js, ILogger<MiniMapInterop> logger, IOptions<MapOptions>? options = null)
    {
        _js = js;
        _logger = logger;
        _options = options?.Value ?? new MapOptions();
    }

    /// <summary>True once the map exists (and until it is disposed).</summary>
    public bool IsReady => _module is not null;

    /// <summary>The map's style could not load after it was created (offline, blocked).</summary>
    public event Action? Failed;

    [JSInvokable]
    public void OnFailed() => Failed?.Invoke();

    /// <summary>
    /// Loads MapLibre if needed and creates the map in <paramref name="host"/>. False when it cannot be shown (no WebGL 2,
    /// offline, bad style) or this wrapper was disposed meanwhile.
    /// </summary>
    public async Task<bool> InitializeAsync(ElementReference host, MiniMapView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (_disposed || _module is not null) return false;
        _selfRef ??= DotNetObjectReference.Create(this);
        try
        {
            var module = await _js.InvokeAsync<IJSObjectReference>("relayMessenger.miniMap.create", host, _options, view, _selfRef);
            if (_disposed)
            {
                // The component went away while MapLibre loaded: free the map at once.
                await DisposeModuleAsync(module);
                return false;
            }
            _module = module;
            return true;
        }
        catch (JSDisconnectedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "The node mini map could not be shown.");
            return false;
        }
    }

    /// <summary>The node moved or another node is shown: draws it and re-centres.</summary>
    public Task SetViewAsync(MiniMapView view) => InvokeSafeAsync("update", view);

    public Task ZoomInAsync() => InvokeSafeAsync("zoomIn");

    public Task ZoomOutAsync() => InvokeSafeAsync("zoomOut");

    private async Task InvokeSafeAsync(string method, params object?[] args)
    {
        var module = _module;
        if (module is null) return;
        try
        {
            await module.InvokeVoidAsync(method, args);
        }
        catch (JSDisconnectedException)
        {
            // Page is unloading.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Mini map call {Method} failed.", method);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        var module = _module;
        _module = null;
        Failed = null;
        _selfRef?.Dispose();
        _selfRef = null;
        if (module is not null) await DisposeModuleAsync(module);
    }

    private async Task DisposeModuleAsync(IJSObjectReference module)
    {
        try
        {
            await module.InvokeVoidAsync("dispose");
            await module.DisposeAsync();
        }
        catch (JSDisconnectedException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error disposing the mini map.");
        }
    }
}
