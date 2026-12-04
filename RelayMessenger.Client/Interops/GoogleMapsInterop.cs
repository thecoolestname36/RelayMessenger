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

/// <summary>A location for the 3D camera (altitude in metres; null when unknown).</summary>
public sealed record MapLocation(double Latitude, double Longitude, double? Altitude);

/// <summary>
/// Google Maps settings (appsettings section <see cref="SectionName"/>), also the options passed to the JS module.
/// The key ships to the browser, so restrict it by HTTP referrer (and to the Maps JavaScript API) in Google Cloud.
/// </summary>
public sealed class GoogleMapsOptions
{
    public const string SectionName = "GoogleMaps";

    /// <summary>Maps JavaScript API key. The map cannot load without it.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Map ID (required for Advanced Markers). <c>DEMO_MAP_ID</c> works for development.</summary>
    public string MapId { get; set; } = "DEMO_MAP_ID";
}

/// <summary>
/// Wraps <c>wwwroot/js/googleMaps.js</c>. One map per app (the Map tab stays mounted). All calls are
/// no-ops until <see cref="InitializeAsync"/> succeeds; JS failures are logged, never thrown.
/// </summary>
public sealed class GoogleMapsInterop : IAsyncDisposable
{
    private readonly IJSRuntime _js;
    private readonly ILogger<GoogleMapsInterop> _logger;
    private readonly GoogleMapsOptions _options;
    private readonly object _gate = new();
    private Task<IJSObjectReference>? _initTask;
    private IJSObjectReference? _mapModule;
    private readonly HashSet<string> _layersInJs = new();
    private DotNetObjectReference<GoogleMapsInterop>? _selfRef;

    /// <summary>The user asked for a node's details from its map popup ("Node details").</summary>
    public event Action<uint>? NodeDetailsRequested;

    [JSInvokable]
    public void OnOpenNode(uint nodeNum) => NodeDetailsRequested?.Invoke(nodeNum);

    /// <summary>The user chose "Message" in a node's map popup.</summary>
    public event Action<uint>? MessageRequested;

    [JSInvokable]
    public void OnMessageNode(uint nodeNum) => MessageRequested?.Invoke(nodeNum);

    /// <summary>The user long-pressed (or right-clicked) the 2D map here: make a waypoint.</summary>
    public event Action<double, double>? WaypointCreateRequested;

    /// <summary>The user chose "Edit" in a waypoint's popup.</summary>
    public event Action<uint>? WaypointEditRequested;

    [JSInvokable]
    public void OnMapLongPress(double latitude, double longitude) => WaypointCreateRequested?.Invoke(latitude, longitude);

    [JSInvokable]
    public void OnEditWaypoint(uint waypointId) => WaypointEditRequested?.Invoke(waypointId);

    public GoogleMapsInterop(IJSRuntime js, ILogger<GoogleMapsInterop> logger, IOptions<GoogleMapsOptions>? options = null)
    {
        _js = js;
        _logger = logger;
        _options = options?.Value ?? new GoogleMapsOptions();
    }

    public IJSObjectReference? MapModule => _mapModule;

    public bool IsInitialized => _mapModule is not null;

    /// <summary>
    /// Waits for the Maps API and the <c>#map</c> element, then creates the map module.
    /// Concurrent callers share one attempt; after a failure the next call retries.
    /// </summary>
    public async Task InitializeAsync()
    {
        Task<IJSObjectReference> task;
        lock (_gate)
        {
            task = _initTask ??= _js.InvokeAsync<IJSObjectReference>("relayMessenger.googleMaps.initSafe", _options).AsTask();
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
            _logger.LogError(ex, "Failed to initialize Google Maps module.");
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

    /// <summary>
    /// Switches between the 2D map and the photorealistic 3D map (nodes with an altitude float at it).
    /// With <paramref name="startAt"/> the 3D camera starts there (the user's location); otherwise it fits all nodes.
    /// Returns false when 3D is unavailable (map not initialized, or the maps3d library failed to load).
    /// </summary>
    public async Task<bool> Set3DAsync(bool enabled, MapLocation? startAt = null)
    {
        var module = _mapModule;
        if (module == null) return false;
        try
        {
            return await module.InvokeAsync<bool>("set3d", enabled, startAt);
        }
        catch (JSDisconnectedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to switch 3D map {State}.", enabled ? "on" : "off");
            return false;
        }
    }

    public Task SetCenter(double lat, double lng) => InvokeSafeAsync("setCenter", "set map center", lat, lng);

    public Task SetZoom(double zoom) => InvokeSafeAsync("setZoom", "set map zoom", zoom);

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
                _logger.LogWarning(ex, "Error during Google Maps module disposal.");
            }
        }
    }
}
