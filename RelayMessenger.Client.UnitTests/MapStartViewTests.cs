using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MapStartViewTests
{
    // ---- validation of Map:DefaultLatitude / DefaultLongitude / DefaultZoom ----

    [Fact]
    public void NothingSet_IsNoDefaultView_AndNoProblem()
    {
        Assert.Null(MapDefaultView.FromSettings(null, null, null, out var problem));
        Assert.Null(problem);
        Assert.Null(MapDefaultView.FromSettings("", "  ", "", out problem));
        Assert.Null(problem);
    }

    [Fact]
    public void LatitudeAndLongitude_WithoutZoom_UseZoomTen()
    {
        var v = MapDefaultView.FromSettings("39.5", "-98.35", null, out var problem);

        Assert.Equal(new MapDefaultView(39.5, -98.35, 10), v);
        Assert.Null(problem);
    }

    [Fact]
    public void AZoom_IsUsed_AndNumbersAreReadWithTheInvariantCulture()
    {
        var old = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            Assert.Equal(new MapDefaultView(39.5, -98.35, 4.5), MapDefaultView.FromSettings(" 39.5 ", "-98.35", "4.5", out _));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = old; }
    }

    [Theory]
    [InlineData("39.5", null, null)]        // longitude missing
    [InlineData(null, "-98", null)]         // latitude missing
    [InlineData(null, null, "4")]           // zoom alone
    [InlineData("91", "0", null)]           // latitude out of range
    [InlineData("-90.1", "0", null)]
    [InlineData("0", "180.5", null)]        // longitude out of range
    [InlineData("0", "-181", null)]
    [InlineData("0", "0", "-1")]            // zoom out of range
    [InlineData("0", "0", "22.5")]
    [InlineData("north", "0", null)]        // unreadable
    [InlineData("0", "0", "far")]
    [InlineData("NaN", "0", null)]
    [InlineData("0", "Infinity", null)]
    public void MissingOutOfRangeOrUnreadable_IsIgnoredWithAProblemToLog(string? lat, string? lon, string? zoom)
    {
        Assert.Null(MapDefaultView.FromSettings(lat, lon, zoom, out var problem));
        Assert.False(string.IsNullOrEmpty(problem));
    }

    [Theory]
    [InlineData("90", "180", "22")]
    [InlineData("-90", "-180", "0")]
    public void TheEdgesOfTheRanges_AreValid(string lat, string lon, string zoom)
        => Assert.NotNull(MapDefaultView.FromSettings(lat, lon, zoom, out _));

    [Fact]
    public void TheMapOptions_ReadTheDefaultViewFromConfigurationText_AndLogAProblemOnce()
    {
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<MeshMapInterop>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<Microsoft.Extensions.Logging.LogLevel>())).Returns(true);

        var ok = new MeshMapInterop(new FakeJsRuntime(), logger.Object, Microsoft.Extensions.Options.Options.Create(
            new MapOptions { DefaultLatitude = "39.5", DefaultLongitude = "-98.35", DefaultZoom = "4" }));
        Assert.Equal(new MapDefaultView(39.5, -98.35, 4), ok.DefaultView);
        logger.Verify(l => l.Log(Microsoft.Extensions.Logging.LogLevel.Warning, It.IsAny<Microsoft.Extensions.Logging.EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);

        var bad = new MeshMapInterop(new FakeJsRuntime(), logger.Object, Microsoft.Extensions.Options.Options.Create(
            new MapOptions { DefaultLatitude = "200", DefaultLongitude = "0" }));
        Assert.Null(bad.DefaultView);
        logger.Verify(l => l.Log(Microsoft.Extensions.Logging.LogLevel.Warning, It.IsAny<Microsoft.Extensions.Logging.EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task TheStartViewIsHandedToTheMapScript_OrNullForToday()
    {
        var module = new FakeJsObjectReference();
        var js = new FakeJsRuntime { Module = module };
        var interop = new MeshMapInterop(js, new Mock<Microsoft.Extensions.Logging.ILogger<MeshMapInterop>>().Object);

        await interop.InitializeAsync(new MapDefaultView(1, 2, 3));

        var options = Assert.IsType<MapJsOptions>(Assert.Single(js.LastArgs!));
        Assert.Equal(new MapDefaultView(1, 2, 3), options.StartView);
    }

    // ---- the "until the user moves the map" rule ----

    private readonly Dictionary<string, string> _store = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private static readonly MapDefaultView Home = new(39.5, -98.35, 4);

    public MapStartViewTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
    }

    [Fact]
    public async Task NoConfiguredView_IsTodaysBehaviour()
    {
        Assert.Null(await new MapStartView(_storage.Object).ResolveAsync(null));
    }

    [Fact]
    public async Task NeverMoved_EveryLoadStartsAtTheDefaultView()
    {
        Assert.Equal(Home, await new MapStartView(_storage.Object).ResolveAsync(Home));
        Assert.Equal(Home, await new MapStartView(_storage.Object).ResolveAsync(Home)); // a later app load
        Assert.Empty(_store);
    }

    [Fact]
    public async Task OnceMoved_ItIsRemembered_AndLaterLoadsBehaveAsToday()
    {
        var first = new MapStartView(_storage.Object);
        Assert.Equal(Home, await first.ResolveAsync(Home));

        await first.MarkMovedAsync(); // a drag, a zoom, or "Me"

        Assert.Equal("1", _store[MapStartView.StorageKey]);
        Assert.Null(await first.ResolveAsync(Home));
        Assert.Null(await new MapStartView(_storage.Object).ResolveAsync(Home)); // a new page load
    }

    [Fact]
    public async Task MovedBeforeAnyDefaultWasConfigured_StillCounts()
    {
        await new MapStartView(_storage.Object).MarkMovedAsync();

        Assert.Null(await new MapStartView(_storage.Object).ResolveAsync(Home));
    }

    [Fact]
    public async Task MarkingMovedTwice_SavesOnce()
    {
        var s = new MapStartView(_storage.Object);
        await s.MarkMovedAsync();
        await s.MarkMovedAsync();

        _storage.Verify(x => x.SetItemAsync(MapStartView.StorageKey, "1"), Times.Once);
    }

    [Fact]
    public async Task StorageThatFails_MeansNotMoved_AndNeverThrows()
    {
        _storage.Setup(s => s.GetItemAsync(MapStartView.StorageKey)).ThrowsAsync(new JSException("blocked"));
        _storage.Setup(s => s.SetItemAsync(MapStartView.StorageKey, It.IsAny<string>())).ThrowsAsync(new JSException("blocked"));
        var s = new MapStartView(_storage.Object);

        Assert.Equal(Home, await s.ResolveAsync(Home));
        await s.MarkMovedAsync();
        Assert.Null(await s.ResolveAsync(Home)); // moved for this visit at least
    }
}
