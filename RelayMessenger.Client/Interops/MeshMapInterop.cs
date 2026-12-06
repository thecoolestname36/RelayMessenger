using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Microsoft.Extensions.Options;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Kml;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Interops;

/// <summary>
/// Minimal marker payload sent to JS (serialized camelCase). Kept small on purpose: the map is
/// re-synced on node updates, so only what the marker and its info window need crosses interop.
/// </summary>
public sealed record MapMarker(
    uint Id,
    string ShortName,
    string LongName,
    double Latitude,
    double Longitude,
    double? Altitude,
    long LastHeardMs,
    bool CanMessage = false)
{
    /// <param name="canMessage">We hold the node's public key, so a DM can be sent (the popup's "Message" button).</param>
    public static MapMarker From(NodeStateModel node, string? shortName = null, bool canMessage = false)
    {
        ArgumentNullException.ThrowIfNull(node);
        var lastHeard = node.LastSeen == default ? 0 : new DateTimeOffset(DateTime.SpecifyKind(node.LastSeen, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        return new MapMarker(
            node.Id,
            shortName ?? string.Empty,
            node.Name,
            node.Latitude,
            node.Longitude,
            node.AltitudeMeters == 0 ? null : node.AltitudeMeters,
            lastHeard,
            canMessage);
    }
}

/// <summary>A KML layer for the map. <see cref="GeoJson"/> is null when JS already has this layer (only visibility changes).</summary>
/// <param name="Cached">The map reads the layer from the device cache (IndexedDB) instead of <paramref name="GeoJson"/>.</param>
public sealed record MapLayerPayload(string Id, string Name, bool Visible, string? GeoJson, IReadOnlyList<KmlGroundOverlay>? Overlays, bool Cached = false);

/// <summary>
/// Map settings (appsettings section <see cref="SectionName"/>), also the options passed to the JS module.
/// The default tiles come from OpenFreeMap: no API key and no usage limits. Any MapLibre style URL works,
/// e.g. a self-hosted one.
/// </summary>
public sealed class MapOptions
{
    public const string SectionName = "Map";

    /// <summary>MapLibre style URL for the light theme.</summary>
    public string StyleUrl { get; set; } = "https://tiles.openfreemap.org/styles/liberty";

    /// <summary>MapLibre style URL for the dark theme.</summary>
    public string DarkStyleUrl { get; set; } = "https://tiles.openfreemap.org/styles/dark";
}

/// <summary>
/// Wraps <c>wwwroot/js/meshMap.js</c>. One map per app (the Map tab stays mounted). All calls are
/// no-ops until <see cref="InitializeAsync"/> succeeds; JS failures are logged, never thrown.
/// </summary>
public sealed class MeshMapInterop : IAsyncDisposable
{
    private readonly IJSRuntime _js;
    private readonly ILogger<MeshMapInterop> _logger;
    private readonly MapOptions _options;
    private readonly object _gate = new();
    private Task<IJSObjectReference>? _initTask;
    private IJSObjectReference? _mapModule;
    private readonly HashSet<string> _layersInJs = new();
    private DotNetObjectReference<MeshMapInterop>? _selfRef;

    /// <summary>The user asked for a node's details from its map popup ("Node details").</summary>
    public event Action<uint>? NodeDetailsRequested;

    [JSInvokable]
    public void OnOpenNode(uint nodeNum) => NodeDetailsRequested?.Invoke(nodeNum);

    /// <summary>The map followed a system light/dark switch (no override saved): true = dark.</summary>
    public event Action<bool>? ThemeChanged;

    [JSInvokable]
    public void OnThemeChanged(bool dark) => ThemeChanged?.Invoke(dark);

    /// <summary>The user chose "Message" in a node's map popup.</summary>
    public event Action<uint>? MessageRequested;

    [JSInvokable]
    public void OnMessageNode(uint nodeNum) => MessageRequested?.Invoke(nodeNum);

    /// <summary>The user long-pressed (or right-clicked) the map here: make a waypoint.</summary>
    public event Action<double, double>? WaypointCreateRequested;

    /// <summary>The user chose "Edit" in a waypoint's popup.</summary>
    public event Action<uint>? WaypointEditRequested;

    [JSInvokable]
    public void OnMapLongPress(double latitude, double longitude) => WaypointCreateRequested?.Invoke(latitude, longitude);

    [JSInvokable]
    public void OnEditWaypoint(uint waypointId) => WaypointEditRequested?.Invoke(waypointId);

    public MeshMapInterop(IJSRuntime js, ILogger<MeshMapInterop> logger, IOptions<MapOptions>? options = null)
    {
        _js = js;
        _logger = logger;
        _options = options?.Value ?? new MapOptions();
    }

    public IJSObjectReference? MapModule => _mapModule;

    public bool IsInitialized => _mapModule is not null;

    /// <summary>
    /// Waits for the map library and the <c>#map</c> element, then creates the map module.
    /// Concurrent callers share one attempt; after a failure the next call retries.
    /// </summary>
    public async Task InitializeAsync()
    {
        Task<IJSObjectReference> task;
        lock (_gate)
        {
            task = _initTask ??= _js.InvokeAsync<IJSObjectReference>("relayMessenger.meshMap.initSafe", _options).AsTask();
        }

        try
        {
            var module = await task;
            _selfRef ??= DotNetObjectReference.Create(this);
            await module.InvokeVoidAsync("setCallbacks", _selfRef);
            _mapModule = module;
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_initTask, task)) _initTask = null; // allow retry
            }
            _logger.LogError(ex, "Failed to initialize map module.");
            throw;
        }
    }

    /// <summary>Adds, moves or removes node markers so the map matches <paramref name="markers"/> (diffed in JS).</summary>
    public Task SyncMarkersAsync(IReadOnlyCollection<MapMarker> markers)
    {
        ArgumentNullException.ThrowIfNull(markers);
        return InvokeSafeAsync("syncMarkers", "sync markers", markers);
    }

    /// <summary>Shows (or with null, removes) the distinct "me" marker.</summary>
    public Task SetMeAsync(MapMarker? me) => InvokeSafeAsync("setMe", "set my marker", me);

    /// <summary>
    /// Makes the map's KML layers match <paramref name="layers"/>. Layer GeoJSON crosses interop once per layer
    /// (later calls only change visibility); layers missing from the list are removed.
    /// </summary>
    public async Task SyncLayersAsync(IReadOnlyCollection<MapLayer> layers, Func<string, bool> isVisible)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(isVisible);
        var loaded = layers.Where(l => l.IsLoaded).ToList(); // packaged layers not downloaded yet are not drawn
        var payload = loaded.Select(l => _layersInJs.Contains(l.Id)
            ? new MapLayerPayload(l.Id, l.Name, isVisible(l.Id), null, null)
            : new MapLayerPayload(l.Id, l.Name, isVisible(l.Id), l.GeoJson, l.Overlays, l.FromDeviceCache)).ToList();
        await InvokeSafeAsync("syncLayers", "sync map layers", payload);
        _layersInJs.Clear();
        foreach (var l in loaded) _layersInJs.Add(l.Id);
    }

    /// <summary>Draws the node-data overlays (precision circles, neighbour links, waypoints, heatmap); empty sections clear them.</summary>
    public Task SetOverlaysAsync(MapOverlayPayload overlays) => InvokeSafeAsync("setOverlays", "set map overlays", overlays);

    /// <summary>Zooms the map to a layer's extent.</summary>
    public Task FitLayerAsync(string id) => InvokeSafeAsync("fitLayer", "fit layer", id);

    /// <summary>Call when the map tab becomes visible: runs deferred fits and refreshes time-based styling.</summary>
    public Task RefreshAsync() => InvokeSafeAsync("refresh", "refresh map");

    /// <summary>Fits the viewport to all markers (including mine) and resumes auto-fitting.</summary>
    public Task FitAllAsync() => InvokeSafeAsync("fitAll", "fit all nodes");

    /// <summary>Pans to a node's marker (mine included), zooms in if needed and opens its info window.</summary>
    public Task FocusNodeAsync(uint id) => InvokeSafeAsync("focusNode", "focus node", id);

    public Task SetCenter(double lat, double lng) => InvokeSafeAsync("setCenter", "set map center", lat, lng);

    public Task SetZoom(double zoom) => InvokeSafeAsync("setZoom", "set map zoom", zoom);

    /// <summary>True when the map shows its dark style (the system setting, or the user's choice from the toolbar button).</summary>
    public async Task<bool> IsDarkAsync()
    {
        if (_mapModule is not { } module) return false;
        try { return await module.InvokeAsync<string>("getTheme") == "dark"; }
        catch (Exception ex) when (ex is JSDisconnectedException or JSException) { return false; }
    }

    /// <summary>Flips the map between its light and dark style (saved on this device) and returns whether it is dark now.</summary>
    public async Task<bool> ToggleDarkAsync()
    {
        if (_mapModule is not { } module) return false;
        try { return await module.InvokeAsync<string>("toggleTheme") == "dark"; }
        catch (Exception ex) when (ex is JSDisconnectedException or JSException) { return false; }
    }

    private async Task InvokeSafeAsync(string method, string description, params object?[] args)
    {
        var module = _mapModule;
        if (module == null) return;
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
            _logger.LogError(ex, "Failed to {Description}.", description);
        }
    }

    public async ValueTask DisposeAsync()
    {
        var module = _mapModule;
        _mapModule = null;
        _layersInJs.Clear();
        lock (_gate) { _initTask = null; }
        _selfRef?.Dispose();
        _selfRef = null;
        if (module != null)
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
                _logger.LogWarning(ex, "Error during map module disposal.");
            }
        }
    }
}
