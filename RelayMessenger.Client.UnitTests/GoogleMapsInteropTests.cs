using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class GoogleMapsInteropTests
{
    private readonly FakeJsObjectReference _module = new();
    private readonly Mock<ILogger<GoogleMapsInterop>> _logger = new();

    private static MapMarker Marker(uint id) => new(id, "AB", "Alpha", 1.0, 2.0, null, 0);

    [Fact]
    public async Task Calls_WithoutInitializedModule_DoNotThrow()
    {
        var interop = new GoogleMapsInterop(new FakeJsRuntime(), _logger.Object);

        await interop.SyncMarkersAsync([Marker(1)]);
        await interop.SetMeAsync(Marker(2));
        await interop.RefreshAsync();
        await interop.FitAllAsync();
        await interop.FocusNodeAsync(42);
        await interop.SetCenter(1, 2);
        await interop.SetZoom(5);

        Assert.Null(interop.MapModule);
        Assert.False(interop.IsInitialized);
    }

    [Fact]
    public async Task Calls_WithModule_InvokeJsFunctions()
    {
        var interop = new GoogleMapsInterop(new FakeJsRuntime { Module = _module }, _logger.Object);
        await interop.InitializeAsync();

        await interop.SyncMarkersAsync([Marker(1)]);
        await interop.SetMeAsync(null);
        await interop.RefreshAsync();
        await interop.FitAllAsync();
        await interop.FocusNodeAsync(42);

        // setCallbacks: the map's "Node details" button calls back into .NET.
        Assert.Equal(new[] { "setCallbacks", "syncMarkers", "setMe", "refresh", "fitAll", "focusNode" }, _module.InvokedIdentifiers);
    }

    [Fact]
    public void OnOpenNode_FromTheMap_RaisesNodeDetailsRequested()
    {
        var interop = new GoogleMapsInterop(new FakeJsRuntime { Module = _module }, _logger.Object);
        uint? asked = null;
        interop.NodeDetailsRequested += n => asked = n;

        interop.OnOpenNode(0x1234);

        Assert.Equal(0x1234u, asked);
    }

    [Fact]
    public void WaypointCallbacks_FromTheMap_RaiseTheirEvents()
    {
        var interop = new GoogleMapsInterop(new FakeJsRuntime { Module = _module }, _logger.Object);
        (double, double)? at = null;
        uint? edit = null;
        interop.WaypointCreateRequested += (lat, lng) => at = (lat, lng);
        interop.WaypointEditRequested += id => edit = id;

        interop.OnMapLongPress(45.5, -93.25);
        interop.OnEditWaypoint(77);

        Assert.Equal((45.5, -93.25), at);
        Assert.Equal(77u, edit);
    }

    [Fact]
    public async Task Set3DAsync_WithoutModule_ReturnsFalse()
    {
        var interop = new GoogleMapsInterop(new FakeJsRuntime(), _logger.Object);

        Assert.False(await interop.Set3DAsync(true));
    }

    [Fact]
    public async Task Set3DAsync_WithModule_InvokesSet3dAndReturnsJsResult()
    {
        _module.Results["set3d"] = true;
        var interop = new GoogleMapsInterop(new FakeJsRuntime { Module = _module }, _logger.Object);
        await interop.InitializeAsync();

        Assert.True(await interop.Set3DAsync(true));
        Assert.Equal(new[] { "setCallbacks", "set3d" }, _module.InvokedIdentifiers);
    }

    [Fact]
    public async Task InitializeAsync_CreatesModuleOnce_AndCachesIt()
    {
        var js = new FakeJsRuntime { Module = _module };
        var interop = new GoogleMapsInterop(js, _logger.Object);

        await Task.WhenAll(interop.InitializeAsync(), interop.InitializeAsync());
        await interop.InitializeAsync();

        Assert.Same(_module, interop.MapModule);
        Assert.Equal(1, js.InitCalls);
    }

    [Fact]
    public async Task InitializeAsync_PassesMapIdOption()
    {
        var js = new FakeJsRuntime { Module = _module };
        var interop = new GoogleMapsInterop(js, _logger.Object, Microsoft.Extensions.Options.Options.Create(new GoogleMapsOptions { MapId = "my-map-id", ApiKey = "k" }));

        await interop.InitializeAsync();

        var options = Assert.IsType<GoogleMapsOptions>(Assert.Single(js.LastArgs!));
        Assert.Equal("my-map-id", options.MapId);
        Assert.Equal("k", options.ApiKey);
    }

    [Fact]
    public async Task InitializeAsync_AfterFailure_Retries()
    {
        var js = new FakeJsRuntime { Module = _module, FailuresBeforeSuccess = 1 };
        var interop = new GoogleMapsInterop(js, _logger.Object);

        await Assert.ThrowsAsync<JSException>(interop.InitializeAsync);
        Assert.False(interop.IsInitialized);

        await interop.InitializeAsync();

        Assert.True(interop.IsInitialized);
        Assert.Equal(2, js.InitCalls);
    }

    [Fact]
    public void MapMarker_From_MapsNodeFields()
    {
        var seen = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var node = new NodeStateModel { Id = 7, Name = "Seven", Latitude = 45.5, Longitude = -122.25, AltitudeMeters = 120, LastSeen = seen };

        var m = MapMarker.From(node, "SVN");

        Assert.Equal(new MapMarker(7, "SVN", "Seven", 45.5, -122.25, 120, new DateTimeOffset(seen).ToUnixTimeMilliseconds()), m);
    }

    [Fact]
    public void MapMarker_From_ZeroAltitudeAndUnknownLastSeen_AreOmitted()
    {
        var m = MapMarker.From(new NodeStateModel { Id = 8, Latitude = 1, Longitude = 1 });

        Assert.Null(m.Altitude);
        Assert.Equal(0, m.LastHeardMs);
        Assert.Equal(string.Empty, m.ShortName);
    }
}

public class FakeJsRuntime : IJSRuntime
{
    public FakeJsObjectReference? Module { get; set; }
    public int FailuresBeforeSuccess { get; set; }
    public int InitCalls { get; private set; }
    public object?[]? LastArgs { get; private set; }

    public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        => InvokeAsync<T>(identifier, default, args);

    public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        if (typeof(T) == typeof(IJSObjectReference))
        {
            InitCalls++;
            LastArgs = args;
            if (FailuresBeforeSuccess-- > 0) throw new JSException("Timed out loading Google Maps.");
            if (Module is not null) return ValueTask.FromResult((T)(object)Module);
        }
        return ValueTask.FromResult(default(T)!);
    }
}

public class FakeJsObjectReference : IJSObjectReference
{
    public List<string> InvokedIdentifiers { get; } = new();
    public Dictionary<string, object> Results { get; } = new();

    public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        => InvokeAsync<T>(identifier, default, args);

    public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
    {
        InvokedIdentifiers.Add(identifier);
        return ValueTask.FromResult(Results.TryGetValue(identifier, out var r) ? (T)r : default(T)!);
    }

    public ValueTask InvokeVoidAsync(string identifier, object?[]? args, CancellationToken cancellationToken = default)
    {
        InvokedIdentifiers.Add(identifier);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
