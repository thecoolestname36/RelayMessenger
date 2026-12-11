using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class MiniMapInteropTests
{
    private static readonly MiniMapView View = new(7, "AB12", false, 52.0, 4.0, null);

    private static MiniMapInterop Make(IJSRuntime js) => new(js, NullLogger<MiniMapInterop>.Instance);

    // ---- when a map is shown ----

    [Fact]
    public void NoPosition_MeansNoMap()
    {
        Assert.Null(MiniMapView.From(7, "AB12", false, null));
    }

    [Fact]
    public void ANodeAtZeroZero_MeansNoMap()
    {
        Assert.Null(MiniMapView.From(7, "AB12", false, new NodeStateModel { Id = 7, Latitude = 0, Longitude = 0 }));
    }

    [Fact]
    public void AKnownPosition_ShowsJustThatNode()
    {
        var v = MiniMapView.From(7, "AB12", true, new NodeStateModel { Id = 7, Latitude = 52.1, Longitude = 4.2 });

        Assert.NotNull(v);
        Assert.Equal((7u, "AB12", true, 52.1, 4.2), (v.Id, v.ShortName, v.IsMe, v.Latitude, v.Longitude));
        Assert.Null(v.RadiusMeters); // exact position: no circle
    }

    [Fact]
    public void AnApproximatePosition_GetsItsPrecisionCircle()
    {
        var v = MiniMapView.From(7, "AB12", false, new NodeStateModel { Id = 7, Latitude = 52.1, Longitude = 4.2, PrecisionBits = 13 });

        Assert.Equal(MapOverlayBuilder.PrecisionRadiusMeters(13), v!.RadiusMeters);
        Assert.True(v.RadiusMeters > 0);
    }

    [Fact]
    public void FullPrecision_HasNoCircle()
    {
        var v = MiniMapView.From(7, "AB12", false, new NodeStateModel { Id = 7, Latitude = 52.1, Longitude = 4.2, PrecisionBits = 32 });

        Assert.Null(v!.RadiusMeters);
    }

    // ---- the distance badge ----

    [Fact]
    public void NoFix_MeansNoDistanceBadge()
    {
        Assert.Null(View.DistanceFrom(null));
    }

    [Fact]
    public void WithAFix_TheBadgeSaysHowFarAndWhichWay()
    {
        var own = new OwnFix(52.0, 3.9, null, DateTime.UtcNow); // about 6.8 km west of the node
        var expected = GeoFormat.Between(52.0, 3.9, 52.0, 4.0);

        Assert.Equal(GeoFormat.Distance(expected.Km, expected.Bearing), View.DistanceFrom(own));
        Assert.EndsWith(" E", View.DistanceFrom(own));
    }

    [Fact]
    public void OurOwnNode_HasNoDistanceBadge()
    {
        var own = new OwnFix(52.0, 4.0, null, DateTime.UtcNow);

        Assert.Null((View with { IsMe = true }).DistanceFrom(own));
    }

    // ---- the interop ----

    [Fact]
    public async Task Initialize_CreatesTheMap_AndReportsReady()
    {
        var js = new FakeJsRuntime { Module = new FakeJsObjectReference() };
        var interop = Make(js);

        Assert.True(await interop.InitializeAsync(default, View));

        Assert.True(interop.IsReady);
        Assert.Equal(1, js.InitCalls);
    }

    [Fact]
    public async Task Initialize_WhenTheMapCannotLoad_ReturnsFalseWithoutThrowing()
    {
        var js = new FakeJsRuntime { FailuresBeforeSuccess = 1, Module = new FakeJsObjectReference() };
        var interop = Make(js);

        Assert.False(await interop.InitializeAsync(default, View));
        Assert.False(interop.IsReady);
        await interop.SetViewAsync(View);   // no-ops
        await interop.ZoomInAsync();
    }

    [Fact]
    public async Task ViewAndZoomCalls_GoToTheMap()
    {
        var module = new FakeJsObjectReference();
        var interop = Make(new FakeJsRuntime { Module = module });
        await interop.InitializeAsync(default, View);

        await interop.SetViewAsync(View with { Latitude = 53 });
        await interop.ZoomInAsync();
        await interop.ZoomOutAsync();

        Assert.Equal(["update", "zoomIn", "zoomOut"], module.InvokedIdentifiers);
    }

    [Fact]
    public async Task Dispose_RemovesTheMap_AndLaterCallsDoNothing()
    {
        var module = new FakeJsObjectReference();
        var interop = Make(new FakeJsRuntime { Module = module });
        await interop.InitializeAsync(default, View);

        await interop.DisposeAsync();
        await interop.DisposeAsync();       // twice is fine
        await interop.ZoomInAsync();

        Assert.False(interop.IsReady);
        Assert.Equal(["dispose"], module.InvokedIdentifiers);
    }

    [Fact]
    public async Task DisposedWhileTheMapIsLoading_RemovesTheMapAsSoonAsItExists()
    {
        var module = new FakeJsObjectReference();
        var gate = new TaskCompletionSource<IJSObjectReference>();
        var interop = Make(new DelayedJsRuntime(gate.Task));

        var init = interop.InitializeAsync(default, View);
        await interop.DisposeAsync();       // the node details closed meanwhile
        gate.SetResult(module);

        Assert.False(await init);
        Assert.False(interop.IsReady);
        Assert.Equal(["dispose"], module.InvokedIdentifiers);
    }

    [Fact]
    public async Task AfterDispose_InitializeDoesNothing()
    {
        var js = new FakeJsRuntime { Module = new FakeJsObjectReference() };
        var interop = Make(js);
        await interop.DisposeAsync();

        Assert.False(await interop.InitializeAsync(default, View));
        Assert.Equal(0, js.InitCalls);
    }

    [Fact]
    public void AStyleFailureInJs_RaisesFailed()
    {
        var interop = Make(new FakeJsRuntime());
        var raised = 0;
        interop.Failed += () => raised++;

        interop.OnFailed();

        Assert.Equal(1, raised);
    }

    private sealed class DelayedJsRuntime(Task<IJSObjectReference> result) : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, default, args);

        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => (T)(await result);
    }
}
