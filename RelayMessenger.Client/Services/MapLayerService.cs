using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Kml;

namespace RelayMessenger.Client.Services;

/// <summary>A KML/KMZ layer for the map, already converted to GeoJSON.</summary>
/// <param name="Packaged">True for layers shipped with the app (<c>wwwroot/layers/</c>); false for user imports.</param>
/// <param name="IsLoaded">False for a packaged layer whose file has not been downloaded yet (it is fetched only when visible).</param>
/// <param name="File">The packaged file name under <c>wwwroot/layers/</c>.</param>
/// <param name="FromDeviceCache">The parsed layer is in the device cache (IndexedDB) and the map reads it from there
/// itself, so its GeoJSON never crosses into .NET (deserializing it took seconds); <paramref name="GeoJson"/> is empty.</param>
public sealed record MapLayer(string Id, string Name, string GeoJson, int FeatureCount, bool Packaged, IReadOnlyList<KmlGroundOverlay>? Overlays = null,
    bool IsLoaded = true, string? File = null, bool FromDeviceCache = false);

/// <summary>An imported layer as persisted in IndexedDB.</summary>
public sealed record StoredMapLayer(string Id, string Name, string GeoJson, int FeatureCount, IReadOnlyList<KmlGroundOverlay>? Overlays = null);

/// <summary>A packaged layer already parsed, kept on the device; <paramref name="Version"/> identifies the file it came from.</summary>
public sealed record CachedMapLayer(string Id, string Version, StoredMapLayer Layer);

/// <summary>What .NET reads back about a cached layer: everything but the (large) GeoJSON and overlay images.</summary>
public sealed record CachedMapLayerInfo(string Id, string Version, string Name, int FeatureCount);

/// <summary>Persistence for imported layers, and a cache of parsed packaged layers (IndexedDB in the browser).</summary>
public interface ILayerStore
{
    Task<IReadOnlyList<StoredMapLayer>> GetAllAsync();
    Task PutAsync(StoredMapLayer layer);
    Task RemoveAsync(string id);
    Task<CachedMapLayerInfo?> GetCachedInfoAsync(string id);
    Task PutCachedAsync(CachedMapLayer layer);
}

public sealed class LayerStoreInterop(IJSRuntime js) : ILayerStore
{
    public async Task<IReadOnlyList<StoredMapLayer>> GetAllAsync()
        => await js.InvokeAsync<StoredMapLayer[]>("relayMessenger.layerStore.getAll") ?? [];

    public async Task PutAsync(StoredMapLayer layer) => await js.InvokeVoidAsync("relayMessenger.layerStore.put", layer);

    public async Task RemoveAsync(string id) => await js.InvokeVoidAsync("relayMessenger.layerStore.remove", id);

    public async Task<CachedMapLayerInfo?> GetCachedInfoAsync(string id)
        => await js.InvokeAsync<CachedMapLayerInfo?>("relayMessenger.layerStore.getCachedInfo", id);

    public async Task PutCachedAsync(CachedMapLayer layer) => await js.InvokeVoidAsync("relayMessenger.layerStore.putCached", layer);
}

/// <summary>
/// Map overlay layers from KMZ/KML. Two sources:
/// <list type="bullet">
/// <item>Packaged: KMZ/KML files in <c>wwwroot/layers/</c> listed in <c>layers.json</c> (<c>[{"id","name","file"}]</c>), downloaded when first shown.</item>
/// <item>Imported: files the user picks in the Map tab, parsed once and stored in IndexedDB (this device only).</item>
/// </list>
/// Parsing a large KMZ takes seconds in WebAssembly (and blocks the page), so a packaged layer is parsed once and kept
/// in IndexedDB, keyed by the file's version (its ETag or Last-Modified, else the app release); a changed file is parsed again.
/// Each layer's on/off state is saved per device (localStorage). Until the user changes it, a packaged layer is on when the
/// deployment names it in <c>Map:DefaultLayers</c> (<see cref="MapOptions.DefaultLayers"/>), else off, and an imported layer is on.
/// Layers are 2D overlays.
/// </summary>
public sealed class MapLayerService
{
    public const string ManifestPath = "layers/layers.json";
    public const string VisibilityStorageKey = "map_layers_visibility";
    private const string PackagedPrefix = "pkg:";
    private const int MaxImportedLayers = 20;

    private readonly HttpClient _http;
    private readonly ILayerStore _store;
    private readonly IStorageInterop _storage;
    private readonly ILaterLibraries _libraries;
    private readonly ILogger<MapLayerService> _logger;
    private readonly List<MapLayer> _layers = new();
    private readonly Dictionary<string, bool> _visibility = new(StringComparer.Ordinal); // saved choices
    private readonly HashSet<string> _defaultOn; // packaged layer ids on until the user chooses (Map:DefaultLayers)
    private Task? _loadTask;

    public MapLayerService(HttpClient http, ILayerStore store, IStorageInterop storage, IOptions<MapOptions> options, ILogger<MapLayerService> logger, ILaterLibraries libraries)
    {
        _libraries = libraries;
        _http = http;
        _store = store;
        _storage = storage;
        _logger = logger;
        _defaultOn = new HashSet<string>((options.Value.DefaultLayers ?? []).Select(id => PackagedPrefix + id), StringComparer.Ordinal);
    }

    public IReadOnlyList<MapLayer> Layers => _layers;
    public string? LastError { get; private set; }
    public event Action? OnChanged;

    public bool IsVisible(string id)
        => _visibility.TryGetValue(id, out var v) ? v : !id.StartsWith(PackagedPrefix, StringComparison.Ordinal) || _defaultOn.Contains(id);

    /// <summary>Loads packaged and stored layers once; concurrent callers share the same load.</summary>
    public Task LoadAsync() => _loadTask ??= LoadCoreAsync();

    private async Task LoadCoreAsync()
    {
        try
        {
            var saved = await _storage.GetItemAsync(VisibilityStorageKey).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(saved))
            {
                foreach (var (id, v) in JsonSerializer.Deserialize<Dictionary<string, bool>>(saved) ?? []) _visibility[id] = v;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read map layer visibility.");
        }

        await LoadPackagedAsync().ConfigureAwait(false);

        try
        {
            foreach (var s in await _store.GetAllAsync().ConfigureAwait(false))
                _layers.Add(new MapLayer(s.Id, s.Name, s.GeoJson, s.FeatureCount, Packaged: false, s.Overlays));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read stored map layers.");
        }
        Raise();
    }

    private sealed record ManifestEntry(string Id, string Name, string File);

    private async Task LoadPackagedAsync()
    {
        ManifestEntry[]? manifest;
        try
        {
            using var response = await _http.GetAsync(ManifestPath).ConfigureAwait(false);
            // A static host may serve its fallback page for a missing manifest; only JSON counts.
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json") return;
            manifest = await response.Content.ReadFromJsonAsync<ManifestEntry[]>().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Offline, timed out, or no manifest: the map works without packaged layers.
            _logger.LogInformation(ex, "No packaged map layers.");
            return;
        }

        // Only the manifest is read here; each file is downloaded when its layer is visible (see EnsureLoadedAsync).
        foreach (var entry in manifest ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry.File) || string.IsNullOrWhiteSpace(entry.Id)) continue;
            var name = string.IsNullOrWhiteSpace(entry.Name) ? Path.GetFileNameWithoutExtension(entry.File) : entry.Name;
            _layers.Add(new MapLayer(PackagedPrefix + entry.Id, name, string.Empty, 0, Packaged: true, IsLoaded: false, File: entry.File));
        }
    }

    /// <summary>
    /// Downloads and parses visible packaged layers that are not loaded yet. Never throws: a failure is reported in
    /// <see cref="LastError"/> and the layer stays unloaded (it is retried the next time it is shown).
    /// </summary>
    public async Task LoadVisibleAsync()
    {
        await LoadAsync().ConfigureAwait(false);
        foreach (var layer in _layers.Where(l => !l.IsLoaded && IsVisible(l.Id)).ToList())
            await EnsureLoadedAsync(layer.Id).ConfigureAwait(false);
    }

    private readonly HashSet<string> _loading = new(StringComparer.Ordinal);

    /// <summary>The layer's file is being downloaded or parsed.</summary>
    public bool IsLoading(string id) => _loading.Contains(id);

    private async Task EnsureLoadedAsync(string id)
    {
        var layer = _layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.IsLoaded || layer.File is null || !_loading.Add(id)) return;
        try
        {
            LastError = null;
            Raise();
            var url = "layers/" + Uri.EscapeDataString(layer.File);
            var version = await FileVersionAsync(url).ConfigureAwait(false); // null when offline
            var cached = await TryGetCachedInfoAsync(id).ConfigureAwait(false);
            MapLayer loaded;
            if (cached is not null && (version is null || cached.Version == version))
            {
                // Parsed before: no download, no parse, and the map reads the GeoJSON from the cache itself.
                loaded = layer with { FeatureCount = cached.FeatureCount, IsLoaded = true, FromDeviceCache = true };
            }
            else
            {
                // The version goes with the request: the service worker keeps files too, and must not answer with an older one
                // that would then be stored here as this version.
                await using var stream = await _http.GetStreamAsync(version is null ? url : $"{url}?v={Uri.EscapeDataString(version)}").ConfigureAwait(false);
                await _libraries.LoadAsync().ConfigureAwait(false); // the XML reader
                var doc = KmlParser.ParseFile(layer.File, await CopyAsync(stream).ConfigureAwait(false));
                loaded = layer with { GeoJson = doc.GeoJson, FeatureCount = doc.FeatureCount, Overlays = doc.Overlays, IsLoaded = true };
                try { await _store.PutCachedAsync(new CachedMapLayer(id, version ?? AppVersion.Current, new StoredMapLayer(id, layer.Name, doc.GeoJson, doc.FeatureCount, doc.Overlays))).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogInformation(ex, "Could not cache map layer {File}; it is parsed again next time.", layer.File); }
            }
            var index = _layers.FindIndex(l => l.Id == id);
            if (index >= 0) _layers[index] = loaded;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Packaged map layer {File} could not be loaded.", layer.File);
            LastError = $"Could not load \"{layer.Name}\": {ErrorText.Of(ex)}";
        }
        finally
        {
            _loading.Remove(id);
        }
        Raise();
    }

    /// <summary>The packaged file's version from a HEAD request (ETag, else Last-Modified, else the release); null when unreachable.</summary>
    private async Task<string?> FileVersionAsync(string url)
    {
        try
        {
            using var response = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url)).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return response.Headers.ETag?.Tag
                ?? response.Content.Headers.LastModified?.ToUniversalTime().ToString("O")
                ?? AppVersion.Current;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    private async Task<CachedMapLayerInfo?> TryGetCachedInfoAsync(string id)
    {
        try { return await _store.GetCachedInfoAsync(id).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogInformation(ex, "Map layer cache unavailable."); return null; }
    }

    /// <summary>Parses a KMZ/KML the user picked and stores it. Throws <see cref="FormatException"/> for unusable files.</summary>
    public async Task<MapLayer> ImportAsync(string fileName, Stream content)
    {
        LastError = null;
        try
        {
            if (_layers.Count(l => !l.Packaged) >= MaxImportedLayers)
                throw new InvalidOperationException($"At most {MaxImportedLayers} imported layers; remove one first.");
            await _libraries.LoadAsync().ConfigureAwait(false); // the XML reader
            var doc = KmlParser.ParseFile(fileName, await CopyAsync(content).ConfigureAwait(false));
            if (doc.FeatureCount == 0) throw new FormatException("No points, lines or polygons found in the file.");

            var layer = new MapLayer("imp:" + Guid.NewGuid().ToString("N"), doc.Name, doc.GeoJson, doc.FeatureCount, Packaged: false, doc.Overlays);
            await _store.PutAsync(new StoredMapLayer(layer.Id, layer.Name, layer.GeoJson, layer.FeatureCount, layer.Overlays)).ConfigureAwait(false);
            _layers.Add(layer);
            _visibility[layer.Id] = true; // a new import is shown straight away
            await SaveVisibilityAsync().ConfigureAwait(false);
            Raise();
            return layer;
        }
        catch (Exception ex)
        {
            LastError = ErrorText.Of(ex);
            Raise();
            throw;
        }
    }

    public async Task RemoveAsync(string id)
    {
        var layer = _layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Packaged) return; // packaged layers can only be hidden
        await _store.RemoveAsync(id).ConfigureAwait(false);
        _layers.Remove(layer);
        if (_visibility.Remove(id)) await SaveVisibilityAsync().ConfigureAwait(false);
        Raise();
    }

    public async Task SetVisibleAsync(string id, bool visible)
    {
        if (IsVisible(id) == visible && _visibility.ContainsKey(id)) return;
        _visibility[id] = visible; // saved explicitly, so a later change of the default never flips it
        await SaveVisibilityAsync().ConfigureAwait(false);
        Raise();
        if (visible) await EnsureLoadedAsync(id).ConfigureAwait(false); // packaged files are fetched on first show
    }

    private async Task SaveVisibilityAsync()
    {
        try { await _storage.SetItemAsync(VisibilityStorageKey, JsonSerializer.Serialize(_visibility)).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not save map layer visibility."); }
    }

    private static async Task<MemoryStream> CopyAsync(Stream source)
    {
        var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            await ms.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            if (ms.Length > KmlParser.MaxBytes) throw new InvalidDataException("File is too large.");
        }
        ms.Position = 0;
        return ms;
    }

    private void Raise() => OnChanged?.Invoke();
}
