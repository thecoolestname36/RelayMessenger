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
    bool CanMessage = false,
    long PositionMs = 0,
    string? Channel = null,
    long BroadcastMs = 0,
    string? Source = null)
{
    // BroadcastMs: our own pin only, when we last broadcast our position (0 = not yet this visit); its age line counts from it.
    /// <param name="canMessage">We hold the node's public key, so a DM can be sent (the popup's "Message" button).</param>
    /// <param name="source">The popup's source line for a position from a DM ("Shared in your DM with ..."), shown in place of the channel.</param>
    /// <param name="channel">The channel the position came on (shown in the popup).</param>
    /// <param name="lastHeard">When a packet of any kind last came from the node; defaults to the position's receipt time. The age shown on the pin is the position's own (<see cref="PositionMs"/>).</param>
    public static MapMarker From(NodeStateModel node, string? shortName = null, bool canMessage = false, string? channel = null, DateTime? lastHeard = null, string? source = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        static long Ms(DateTime t) => t == default ? 0 : new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var heard = lastHeard is { } h && h > node.LastSeen ? h : node.LastSeen;
        return new MapMarker(
            node.Id,
            shortName ?? string.Empty,
            node.Name,
            node.Latitude,
            node.Longitude,
            node.AltitudeMeters == 0 ? null : node.AltitudeMeters,
            Ms(heard),
            canMessage,
            Ms(node.Timestamp),
            channel,
            Source: source);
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

    // The default view is text, not numbers: a value that is not a number would otherwise make the configuration binder throw
    // and take the whole options object (the map style too) with it. MapDefaultView.FromSettings reads and checks them.

    /// <summary>Where the map first looks, until the user moves it: latitude (with <see cref="DefaultLongitude"/>). Unset: no default view.</summary>
    public string? DefaultLatitude { get; set; }

    /// <summary>Longitude of the default view.</summary>
    public string? DefaultLongitude { get; set; }

    /// <summary>Zoom of the default view (0 to 22; 10 when unset).</summary>
    public string? DefaultZoom { get; set; }

    /// <summary>
    /// The packaged layers (ids in <c>wwwroot/layers/layers.json</c>) that are on for a user who has not chosen yet; every other
    /// packaged layer starts off. A layer's file is downloaded only while it is on, so a large one costs nothing until shown.
    /// </summary>
    public string[] DefaultLayers { get; set; } = [];
}

/// <summary>What <c>initSafe</c> gets: the styles, and the view to start at (null = fit the nodes, as before).</summary>
public sealed record MapJsOptions(string StyleUrl, string DarkStyleUrl, MapDefaultView? StartView);

/// <summary>
/// Wraps <c>wwwroot/js/meshMap.js</c>. One map per app (the Map tab stays mounted). All calls are
/// no-ops until <see cref="InitializeAsync"/> succeeds; JS failures are logged, never thrown.
/// </summary>
public sealed class MeshMapInterop : IAsyncDisposable
{
    private readonly IJSRuntime _js;
    private readonly ILogger<MeshMapInterop> _logger;
    private readonly MapOptions _options;
    private readonly MapDefaultView? _defaultView;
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

    /// <summary>"Details" in a waypoint's popup.</summary>
    public event Action<uint>? PinDetailsRequested;

    [JSInvokable]
    public void OnPinDetails(uint waypointId) => PinDetailsRequested?.Invoke(waypointId);

    /// <summary>The user moved the map (dragged, zoomed, "Me", zoom to a layer): the operator's default view stops applying.</summary>
    public event Action? UserMovedMap;

    [JSInvokable]
    public void OnUserMoved() => UserMovedMap?.Invoke();

    public MeshMapInterop(IJSRuntime js, ILogger<MeshMapInterop> logger, IOptions<MapOptions>? options = null)
    {
        _js = js;
        _logger = logger;
        _options = options?.Value ?? new MapOptions();
        _defaultView = MapDefaultView.FromSettings(_options.DefaultLatitude, _options.DefaultLongitude, _options.DefaultZoom, out var problem);
        if (problem is not null) _logger.LogWarning("Map default view ignored: {Problem}", problem);
    }

    /// <summary>The operator's default view (<c>Map:Default*</c>), or null when none is set or it is not valid.</summary>
    public MapDefaultView? DefaultView => _defaultView;

    /// <summary>
    /// Waits for the map library and the <c>#map</c> element, then creates the map module.
    /// Concurrent callers share one attempt; after a failure the next call retries.
    /// </summary>
    /// <param name="startView">The view to start at (see <see cref="MapStartView.ResolveAsync"/>); null fits the nodes.</param>
    public async Task InitializeAsync(MapDefaultView? startView = null)
    {
        Task<IJSObjectReference> task;
        lock (_gate)
        {
            task = _initTask ??= _js.InvokeAsync<IJSObjectReference>("relayMessenger.meshMap.initSafe",
                new MapJsOptions(_options.StyleUrl, _options.DarkStyleUrl, startView)).AsTask();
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

    /// <summary>
    /// Adds, moves or removes node markers so the map matches <paramref name="markers"/> (diffed in JS).
    /// <paramref name="refit"/>: the set of shown nodes changed by the user's choice (channels), so the automatic fit runs again
    /// (still never over a map the user moved, or over the default view).
    /// </summary>
    public Task SyncMarkersAsync(IReadOnlyCollection<MapMarker> markers, bool refit = false)
    {
        ArgumentNullException.ThrowIfNull(markers);
        return InvokeSafeAsync("syncMarkers", "sync markers", markers, refit);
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

    /// <summary>Pans to a node's marker (mine included), zooms in if needed and opens its info window.</summary>
    public Task FocusNodeAsync(uint id) => InvokeSafeAsync("focusNode", "focus node", id);

    /// <summary>Pans to a waypoint that is drawn and opens its popup.</summary>
    public Task FocusWaypointAsync(uint id) => InvokeSafeAsync("focusWaypoint", "focus waypoint", id);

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
