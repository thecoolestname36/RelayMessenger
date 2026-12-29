using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MapLayerServiceTests
{
    private const string Kml = "<kml><Document><name>Sample</name><Placemark><name>P</name><Point><coordinates>1,2</coordinates></Point></Placemark></Document></kml>";

    private readonly FakeStore _store = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Dictionary<string, (string ContentType, string Body)> _files = new();

    private MapLayerService Create(params string[] defaultLayers)
        => new(new HttpClient(new FakeHandler(_files)) { BaseAddress = new Uri("http://localhost/") }, _store, _storage.Object, Microsoft.Extensions.Options.Options.Create(new MapOptions { DefaultLayers = defaultLayers }), NullLogger<MapLayerService>.Instance, Mock.Of<ILaterLibraries>());

    private static MemoryStream Bytes(string s) => new(Encoding.UTF8.GetBytes(s));

    [Fact]
    public async Task ImportAsync_StoresLayer_AndListsIt()
    {
        var service = Create();

        var layer = await service.ImportAsync("sample.kml", Bytes(Kml));

        Assert.Equal("Sample", layer.Name);
        Assert.Equal(1, layer.FeatureCount);
        Assert.False(layer.Packaged);
        Assert.Single(service.Layers);
        Assert.Single(_store.Items);
    }

    [Fact]
    public async Task ImportAsync_WithoutDrawableFeatures_ThrowsAndStoresNothing()
    {
        var service = Create();

        await Assert.ThrowsAsync<FormatException>(() => service.ImportAsync("e.kml", Bytes("<kml><Document/></kml>")));

        Assert.Empty(service.Layers);
        Assert.Empty(_store.Items);
        Assert.NotNull(service.LastError);
    }

    [Fact]
    public async Task RemoveAsync_DeletesImportedLayer()
    {
        var service = Create();
        var layer = await service.ImportAsync("sample.kml", Bytes(Kml));

        await service.RemoveAsync(layer.Id);

        Assert.Empty(service.Layers);
        Assert.Empty(_store.Items);
    }

    [Fact]
    public async Task Import_IsVisibleAndSaved_AndHidingIsSaved()
    {
        var service = Create();
        var layer = await service.ImportAsync("sample.kml", Bytes(Kml));
        Assert.True(service.IsVisible(layer.Id));
        _storage.Verify(s => s.SetItemAsync(MapLayerService.VisibilityStorageKey, It.Is<string>(j => j.Contains($"\"{layer.Id}\":true"))), Times.Once);

        await service.SetVisibleAsync(layer.Id, false);

        Assert.False(service.IsVisible(layer.Id));
        _storage.Verify(s => s.SetItemAsync(MapLayerService.VisibilityStorageKey, It.Is<string>(j => j.Contains($"\"{layer.Id}\":false"))), Times.Once);
    }

    [Fact]
    public async Task PackagedLayer_UsesTheDefaultLayersSetting_UntilTheUserChooses()
    {
        _files["/layers/layers.json"] = ("application/json",
            "[{\"id\":\"on\",\"name\":\"On\",\"file\":\"trail.kml\"},{\"id\":\"off\",\"name\":\"Off\",\"file\":\"trail.kml\"}]");
        _files["/layers/trail.kml"] = ("application/vnd.google-earth.kml+xml", Kml);
        _storage.Setup(s => s.GetItemAsync(MapLayerService.VisibilityStorageKey)).ReturnsAsync("{\"pkg:off\":true}");
        var service = Create("on");

        await service.LoadVisibleAsync();

        Assert.True(service.IsVisible("pkg:on"));   // Map:DefaultLayers
        Assert.True(service.IsVisible("pkg:off"));  // the user's saved choice beats the default
        Assert.All(service.Layers, l => Assert.True(l.IsLoaded));
    }

    [Fact]
    public async Task APackagedLayer_IsOffUnlessDefaultLayersNamesIt_AndOnlyAnOnLayerIsDownloaded()
    {
        _files["/layers/layers.json"] = ("application/json", "[{\"id\":\"t\",\"name\":\"T\",\"file\":\"trail.kml\"}]");
        _files["/layers/trail.kml"] = ("application/vnd.google-earth.kml+xml", Kml);

        var off = Create();
        await off.LoadVisibleAsync();
        Assert.False(off.IsVisible("pkg:t"));
        Assert.False(Assert.Single(off.Layers).IsLoaded); // never downloaded while off

        var on = Create("t");
        await on.LoadVisibleAsync();
        Assert.True(on.IsVisible("pkg:t"));
        Assert.True(Assert.Single(on.Layers).IsLoaded);
    }

    [Fact]
    public async Task HiddenPackagedLayer_IsNotDownloaded()
    {
        _files["/layers/layers.json"] = ("application/json", "[{\"id\":\"t\",\"name\":\"T\",\"file\":\"trail.kml\"}]");
        _files["/layers/trail.kml"] = ("application/vnd.google-earth.kml+xml", Kml);
        _storage.Setup(s => s.GetItemAsync(MapLayerService.VisibilityStorageKey)).ReturnsAsync("{\"pkg:t\":false}");
        var service = Create("t");

        await service.LoadVisibleAsync();

        Assert.False(Assert.Single(service.Layers).IsLoaded);
        await service.SetVisibleAsync("pkg:t", true);
        Assert.True(Assert.Single(service.Layers).IsLoaded);
    }

    [Fact]
    public async Task PackagedLayer_IsParsedOnce_ThenComesFromTheDeviceCache()
    {
        _files["/layers/layers.json"] = ("application/json", "[{\"id\":\"t\",\"name\":\"T\",\"file\":\"trail.kml\"}]");
        _files["/layers/trail.kml"] = ("application/vnd.google-earth.kml+xml", Kml);
        await Create("t").LoadVisibleAsync();
        var cached = Assert.Single(_store.Cache.Values);
        Assert.Equal("pkg:t", cached.Id);
        Assert.Equal(1, cached.Layer.FeatureCount);

        // Next load: the same file version, served from the cache (prove it by changing what the server would send).
        _files["/layers/trail.kml"] = ("application/vnd.google-earth.kml+xml", "<kml><Document/></kml>");
        var next = Create("t");
        await next.LoadVisibleAsync();

        var layer = Assert.Single(next.Layers);
        Assert.True(layer.IsLoaded);
        Assert.Equal(1, layer.FeatureCount);
        Assert.True(layer.FromDeviceCache); // the map reads the GeoJSON from the cache itself
        Assert.Equal("", layer.GeoJson);
        Assert.Empty(_store.Items); // the cache never shows up as an imported layer
    }

    [Fact]
    public async Task CachedPackagedLayer_IsUsedOffline()
    {
        _files["/layers/layers.json"] = ("application/json", "[{\"id\":\"t\",\"name\":\"T\",\"file\":\"trail.kml\"}]");
        _store.Cache["pkg:t"] = new CachedMapLayer("pkg:t", "some older version", new StoredMapLayer("pkg:t", "T", "{}", 7));
        // trail.kml is unreachable (404): the cached copy is still better than nothing.
        var service = Create("t");

        await service.LoadVisibleAsync();

        Assert.Equal(7, Assert.Single(service.Layers).FeatureCount);
    }

    [Fact]
    public async Task LoadAsync_ReadsPackagedManifestStoredLayersAndHiddenIds()
    {
        _files["/layers/layers.json"] = ("application/json", "[{\"id\":\"trail\",\"name\":\"Trail\",\"file\":\"trail.kml\"}]");
        _files["/layers/trail.kml"] = ("application/vnd.google-earth.kml+xml", Kml);
        _store.Items.Add(new StoredMapLayer("imp:1", "Mine", "{}", 3));
        _storage.Setup(s => s.GetItemAsync(MapLayerService.VisibilityStorageKey)).ReturnsAsync("{\"imp:1\":false}");
        var service = Create();

        await service.LoadAsync();
        await service.LoadAsync(); // second call is a no-op

        Assert.Equal(new[] { "pkg:trail", "imp:1" }, service.Layers.Select(l => l.Id));
        Assert.True(service.Layers[0].Packaged);
        Assert.Equal("Trail", service.Layers[0].Name);
        Assert.False(service.IsVisible("imp:1"));
        Assert.False(service.IsVisible("pkg:trail")); // not in Map:DefaultLayers: off
    }

    [Fact]
    public async Task LoadAsync_SpaFallbackInsteadOfManifest_IsIgnored()
    {
        _files["/layers/layers.json"] = ("text/html", "<html></html>");
        var service = Create();

        await service.LoadAsync();

        Assert.Empty(service.Layers);
    }

    [Fact]
    public async Task RemoveAsync_PackagedLayer_IsKept()
    {
        _files["/layers/layers.json"] = ("application/json", "[{\"id\":\"trail\",\"name\":\"Trail\",\"file\":\"trail.kml\"}]");
        _files["/layers/trail.kml"] = ("text/xml", Kml);
        var service = Create();
        await service.LoadAsync();

        await service.RemoveAsync("pkg:trail");

        Assert.Single(service.Layers);
    }

    private sealed class FakeStore : ILayerStore
    {
        public List<StoredMapLayer> Items { get; } = new();
        public Task<IReadOnlyList<StoredMapLayer>> GetAllAsync() => Task.FromResult<IReadOnlyList<StoredMapLayer>>(Items.ToList());
        public Task PutAsync(StoredMapLayer layer) { Items.RemoveAll(i => i.Id == layer.Id); Items.Add(layer); return Task.CompletedTask; }
        public Task RemoveAsync(string id) { Items.RemoveAll(i => i.Id == id); return Task.CompletedTask; }
        public Dictionary<string, CachedMapLayer> Cache { get; } = new();
        public Task<CachedMapLayerInfo?> GetCachedInfoAsync(string id)
            => Task.FromResult(Cache.TryGetValue(id, out var c) ? new CachedMapLayerInfo(c.Id, c.Version, c.Layer.Name, c.Layer.FeatureCount) : null);
        public Task PutCachedAsync(CachedMapLayer layer) { Cache[layer.Id] = layer; return Task.CompletedTask; }
    }

    private sealed class FakeHandler(Dictionary<string, (string ContentType, string Body)> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!files.TryGetValue(request.RequestUri!.AbsolutePath, out var f)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(f.Body, Encoding.UTF8, f.ContentType) });
        }
    }
}
