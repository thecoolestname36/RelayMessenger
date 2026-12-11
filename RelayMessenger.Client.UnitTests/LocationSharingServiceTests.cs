using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class LocationSharingServiceTests
{
    private static readonly GeoPosition Home = new(47.6000, -122.3000, 12.4, 5);
    // ~111 m north of Home (0.001 deg latitude).
    private static readonly GeoPosition North111m = new(47.6010, -122.3000, 12.4, 5);
    // ~11 m north of Home: GPS jitter, below the default 100 m threshold.
    private static readonly GeoPosition North11m = new(47.6001, -122.3000, 12.4, 5);

    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly LocationJsRuntime _js = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly LocationSharingService _service;
    private readonly MessageRouterService _router;
    private readonly OwnLocation _own = new();

    public LocationSharingServiceTests()
    {
        _mqtt.SetupGet(m => m.Region).Returns("US");
        TestChannels.AlreadyParticipating(_storage);
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        var identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        var channels = TestChannels.WithLongFast(_storage.Object);
        _router = new MessageRouterService(_mqtt.Object, nodes, identity, channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        _service = new LocationSharingService(new GeolocationInterop(_js), _router, _storage.Object, NullLogger<LocationSharingService>.Instance, _time, ownLocation: _own);
    }

    private void VerifyPublished(int times)
        => _mqtt.Verify(m => m.PublishAsync(It.Is<string>(t => t.StartsWith("msh/US/2/e/LongFast/")), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Exactly(times));

    [Fact]
    public async Task SendOnceAsync_PublishesPosition()
    {
        await _service.SendOnceAsync();

        VerifyPublished(1);
        Assert.NotNull(_service.LastSent);
        Assert.NotNull(_service.LastSentUtc);
        Assert.Null(_service.LastError);
    }

    [Fact]
    public async Task FirstFix_IsSentImmediately()
    {
        await _service.OnFixAsync(Home);

        Assert.Equal(PositionSendReason.Initial, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(1);
    }

    [Fact]
    public async Task Moving_BeyondMinimumDistance_AfterMinimumInterval_SendsOnChange()
    {
        await _service.OnFixAsync(Home);
        await _service.EvaluateAndSendAsync(CancellationToken.None);

        _time.Advance(TimeSpan.FromSeconds(31));
        await _service.OnFixAsync(North111m);

        Assert.Equal(PositionSendReason.Moved, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(2);
        Assert.Equal(North111m, _service.LastSent);
    }

    [Fact]
    public async Task Moving_TooSoon_WaitsForMinimumInterval()
    {
        await _service.OnFixAsync(Home);
        await _service.EvaluateAndSendAsync(CancellationToken.None);

        _time.Advance(TimeSpan.FromSeconds(10));
        await _service.OnFixAsync(North111m);
        Assert.Equal(PositionSendReason.None, await _service.EvaluateAndSendAsync(CancellationToken.None));

        _time.Advance(TimeSpan.FromSeconds(21));
        Assert.Equal(PositionSendReason.Moved, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(2);
    }

    [Fact]
    public async Task SmallMovement_IsNotSent_UntilInterval()
    {
        await _service.OnFixAsync(Home);
        await _service.EvaluateAndSendAsync(CancellationToken.None);

        _time.Advance(TimeSpan.FromMinutes(2));
        await _service.OnFixAsync(North11m);
        Assert.Equal(PositionSendReason.None, await _service.EvaluateAndSendAsync(CancellationToken.None));

        _time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(PositionSendReason.Interval, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(2);
    }

    [Fact]
    public async Task SmartDisabled_MovementIsNotSent()
    {
        await _service.UpdateSettingsAsync(_service.Settings with { SmartEnabled = false });
        await _service.OnFixAsync(Home);
        await _service.EvaluateAndSendAsync(CancellationToken.None);

        _time.Advance(TimeSpan.FromMinutes(1));
        await _service.OnFixAsync(North111m);

        Assert.Equal(PositionSendReason.None, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(1);
    }

    [Fact]
    public async Task SendWhileTheRelayIsDown_IsQueued_NotAnError()
    {
        // The router's OutboundQueue holds the position until the relay is back, so sharing sees no failure.
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("not connected"));
        await _service.OnFixAsync(Home);

        Assert.Equal(PositionSendReason.Initial, await _service.EvaluateAndSendAsync(CancellationToken.None));
        Assert.Null(_service.LastError);
        Assert.Equal(1, _router.QueuedCount);
    }

    [Fact]
    public async Task UpdateSettingsAsync_ClampsAndPersists()
    {
        await _service.UpdateSettingsAsync(new PositionBroadcastSettings(IntervalMinutes: 100000, SmartEnabled: true, SmartMinDistanceMeters: 1, SmartMinIntervalSeconds: 0));

        Assert.Equal(new PositionBroadcastSettings(1440, true, 10, 5), _service.Settings);
        _storage.Verify(s => s.SetItemAsync("location_sharing", It.Is<string>(j =>
            j.Contains("\"IntervalMinutes\":1440") && j.Contains("\"SmartMinDistanceMeters\":10"))), Times.Once);
    }

    [Theory]
    [InlineData("granted")]
    [InlineData("prompt")]
    [InlineData("denied")]
    [InlineData("unsupported")]
    public async Task LoadAsync_FirstRun_NeverStartsSharing_AndOffersThePrompt(string permission)
    {
        _js.Permission = permission;

        await _service.LoadAsync();

        Assert.False(_service.IsSharing);
        Assert.True(_service.IsLoaded);
        Assert.True(_service.ShowPrompt(false));
        Assert.False(_js.WatchStarted);
        _storage.Verify(s => s.SetItemAsync("location_sharing", It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task DismissPrompt_HidesTheBannerForThisVisitOnly_NothingIsSaved()
    {
        await _service.LoadAsync();
        Assert.True(_service.ShowPrompt(false));

        _service.DismissPrompt();

        Assert.False(_service.ShowPrompt(false));
        _storage.Verify(s => s.SetItemAsync(It.Is<string>(k => k.Contains("dismiss")), It.IsAny<string>()), Times.Never);
        // the next load (a new service) asks again: see LoadAsync_FirstRun_NeverStartsSharing_AndOffersThePrompt
    }

    [Fact]
    public async Task StartSharing_MarksEverEnabled_OnceAFixArrives_SoThePromptStaysGone_EvenAfterTurningOff()
    {
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        Assert.True(_service.ShowPrompt(attempted: true)); // nothing has worked yet
        await _service.OnFixAsync(Home);
        await _service.StopSharingAsync();

        Assert.False(_service.IsSharing);
        Assert.True(_service.EverEnabled);
        Assert.False(_service.ShowPrompt(false));
        _storage.Verify(s => s.SetItemAsync("location_sharing", It.Is<string>(j => j.Contains("\"EverEnabled\":true"))), Times.AtLeastOnce);
    }

    [Fact]
    public async Task StartSharing_AsksTheBrowserForTheWatchBeforeAnyOtherAwait()
    {
        // The permission prompt must be raised inside the user gesture: the watch is requested before the preference is saved.
        var order = new List<string>();
        _js.OnInvoke = id => order.Add(id);
        _storage.Setup(s => s.SetItemAsync("location_sharing", It.IsAny<string>())).Callback(() => order.Add("persist")).Returns(Task.CompletedTask);

        await _service.StartSharingAsync();
        try
        {
            Assert.Equal("relayMessenger.geolocation.watchPosition", order[0]);
            Assert.DoesNotContain("persist", order); // saved only once a fix proves it works
            await _service.OnFixAsync(Home);
            Assert.Contains("persist", order);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task StartSharing_ThatIsDenied_SavesNothing_AndTheFirstRunPromptStays()
    {
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        _js.WatchError!("User denied Geolocation"); // the browser's answer arrives after the watch started

        Assert.Equal(LocationStatus.Blocked, _service.Status);
        Assert.False(_service.EverEnabled);
        Assert.True(_service.ShowPrompt(false));
        _storage.Verify(s => s.SetItemAsync("location_sharing", It.Is<string>(j => j.Contains("\"Enabled\":true") || j.Contains("\"EverEnabled\":true"))), Times.Never);
        await _service.StopSharingAsync();
    }

    [Fact]
    public async Task StartSharing_WhenTheWatchCannotStart_IsNotSharing_AndSavesNothing()
    {
        _js.FailWatch = true;
        await _service.LoadAsync();

        await _service.StartSharingAsync();

        Assert.False(_service.IsSharing);
        Assert.False(_service.EverEnabled);
        Assert.True(_service.ShowPrompt(false));
        Assert.NotNull(_service.LastError);
        _storage.Verify(s => s.SetItemAsync("location_sharing", It.Is<string>(j => j.Contains("\"Enabled\":true"))), Times.Never);
    }

    [Theory]
    [InlineData("insecure", LocationAvailability.Insecure)]
    [InlineData("unavailable", LocationAvailability.NoBrowserSupport)]
    [InlineData("granted", LocationAvailability.Available)]
    [InlineData("unsupported", LocationAvailability.Available)]
    public async Task Availability_FollowsThePermissionProbe(string permission, LocationAvailability expected)
    {
        _js.Permission = permission;

        await _service.RefreshPermissionAsync();

        Assert.Equal(expected, _service.Availability);
        Assert.False(_service.IsBlocked);
    }

    [Theory]
    [InlineData("prompt", false)]      // never answered: the tap opens the Position settings, it does not raise the browser's prompt
    [InlineData("granted", true)]
    [InlineData("unsupported", false)] // no Permissions API (Safari) and never enabled here: not approved as far as we know
    [InlineData("denied", false)]      // blocked: the tap re-asks instead (RetryPermissionAsync)
    [InlineData("insecure", false)]    // plain http: no geolocation, the tap opens the settings that explain it
    [InlineData("unavailable", false)]
    public async Task TapStartsSharing_OnlyWhenOffAndTheBrowserCanAsk(string permission, bool expected)
    {
        _js.Permission = permission;
        await _service.LoadAsync();
        await _service.RefreshPermissionAsync();

        Assert.Equal(expected, _service.TapStartsSharing);
    }

    [Fact]
    public async Task TapStartsSharing_WithoutAPermissionsApi_OnlyAfterItWorkedHereBefore()
    {
        _js.Permission = "unsupported";
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":false,\"EverEnabled\":true}");
        await _service.LoadAsync();
        await _service.RefreshPermissionAsync();
        Assert.True(_service.TapStartsSharing);
    }

    [Fact]
    public async Task TapStartsSharing_IsFalseWhileSharing()
    {
        _js.Permission = "granted";
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        try { Assert.False(_service.TapStartsSharing); }
        finally { await _service.StopSharingAsync(); }
        Assert.True(_service.TapStartsSharing);
    }

    [Fact]
    public async Task WatchError_ThatIsNotADenial_IsClearedByTheNextFix()
    {
        await _service.StartSharingAsync();
        try
        {
            await WaitUntilAsync(() => _service.LastSent is not null); // the send loop's first send must not race the error
            _js.WatchError?.Invoke("Timed out waiting for a location fix.");
            Assert.Equal(LocationStatus.Error, _service.Status);
            Assert.False(_service.IsBlocked);

            await _service.OnFixAsync(Home);

            Assert.Null(_service.LastError);
            Assert.Equal(LocationStatus.Active, _service.Status);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task WatchError_PositionUnavailable_IsUnavailableStatus_AndClearedByTheNextFix()
    {
        await _service.LoadAsync(); // the banner shows only once the saved choice is read
        await _service.StartSharingAsync();
        try
        {
            await WaitUntilAsync(() => _service.LastSent is not null); // the send loop's first send must not race the error
            _js.WatchError?.Invoke(LocationHelp.PositionUnavailableText); // code 2: device location off, or no fix
            Assert.Equal(LocationStatus.Unavailable, _service.Status);
            Assert.False(_service.IsBlocked);
            Assert.True(_service.ShowPrompt(false));

            await _service.OnFixAsync(Home);

            Assert.Null(_service.LastError);
            Assert.Equal(LocationStatus.Active, _service.Status);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task WatchError_Denied_BlocksUntilAFix()
    {
        await _service.StartSharingAsync();
        try
        {
            await WaitUntilAsync(() => _service.LastSent is not null); // the send loop's first send must not race the error
            _js.WatchError?.Invoke("Location permission denied.");
            Assert.Equal(LocationStatus.Blocked, _service.Status);

            await _service.OnFixAsync(Home);

            Assert.Equal(LocationStatus.Active, _service.Status);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task LoadAsync_SavedOn_ButTheBrowserWouldAsk_DoesNotStart_AndKeepsAskingWithTheBanner()
    {
        _js.Permission = "prompt"; // a one-time grant ended or the site was reset
        var order = new List<string>();
        _js.OnInvoke = id => order.Add(id);
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":true,\"EverEnabled\":true}");

        await _service.LoadAsync();

        Assert.DoesNotContain("relayMessenger.geolocation.watchPosition", order); // no browser prompt on load
        Assert.False(_service.IsSharing);
        Assert.True(_service.ShowPrompt(false));
        _storage.Verify(s => s.SetItemAsync("location_sharing", It.IsAny<string>()), Times.Never); // still saved as on
    }

    [Fact]
    public async Task Enabling_WithNoPositionChannel_PicksNoChannel()
    {
        await _router.Channels.SaveAsync(new List<ChannelConfig> { new("Primary", "AQ==", 14, BroadcastPosition: false), new("Other", "AQ==", 12, BroadcastPosition: false) });
        Assert.Null(_router.Channels.BroadcastChannel);

        await _service.LoadAsync();
        await _service.StartSharingAsync();
        try
        {
            Assert.Null(_router.Channels.BroadcastChannel);
            Assert.True(_service.IsSharing);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task ResumingASavedOn_PicksNoChannel()
    {
        _js.Permission = "granted";
        await _router.Channels.SaveAsync(new List<ChannelConfig> { new("Primary", "AQ==", 14, BroadcastPosition: false) });
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":true,\"EverEnabled\":true}");

        await _service.LoadAsync();
        try { Assert.Null(_router.Channels.BroadcastChannel); }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task AnOptOut_IsSaved_KeepsTheBannerAway_UntilSharingIsTurnedOnAgain()
    {
        _js.Permission = "granted";
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        await _service.StopSharingAsync(); // the Settings switch, with no fix ever

        _storage.Verify(s => s.SetItemAsync("location_sharing", It.Is<string>(j => j.Contains("\"OptedOut\":true"))), Times.Once);
        Assert.False(_service.ShowPrompt(false));

        // a later visit: still opted out
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":false,\"EverEnabled\":false,\"OptedOut\":true}");
        var next = new LocationSharingService(new GeolocationInterop(_js), _router, _storage.Object, NullLogger<LocationSharingService>.Instance, _time);
        await next.LoadAsync();
        Assert.False(next.ShowPrompt(false));

        // the icon or the switch turns it on: the opt-out is cleared and saved at once
        _js.Permission = "denied";
        await next.StartSharingAsync();
        try
        {
            Assert.False(next.OptedOut);
            _storage.Verify(s => s.SetItemAsync("location_sharing", It.Is<string>(j => j.Contains("\"OptedOut\":false") && j.Contains("\"Enabled\":false"))), Times.AtLeastOnce);
        }
        finally { await next.StopSharingAsync(); }
    }

    [Fact]
    public async Task TurningOnAgain_AfterAnOptOut_ClearsItAndPicksNoChannel()
    {
        _js.Permission = "granted";
        await _router.Channels.SaveAsync(new List<ChannelConfig> { new("Primary", "AQ==", 14, BroadcastPosition: false) });
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":false,\"EverEnabled\":true,\"OptedOut\":true}");
        await _service.LoadAsync();
        var writes = new List<string>();
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string>((k, v) => writes.Add(k == "location_sharing" && v.Contains("\"OptedOut\":false") ? "optin" : k))
            .Returns(Task.CompletedTask);

        await _service.StartSharingAsync();
        try
        {
            Assert.Contains("optin", writes);
            Assert.DoesNotContain("mesh_channels", writes);
            Assert.Null(_router.Channels.BroadcastChannel);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task SharingOn_WithNoPositionChannelChosen_IsNotNagged_AndARestartKeepsTheChoice()
    {
        _js.Permission = "granted";
        await _router.Channels.SaveAsync(new List<ChannelConfig> { new("Primary", "AQ==", 14, BroadcastPosition: false) }); // None chosen (or never set): set before sharing starts, or its first send could win the race
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        try
        {
            await _service.OnFixAsync(Home);
            await WaitUntilAsync(() => _service.LastError == NoPositionChannelException.Text);

            Assert.False(_service.ShowPrompt(false)); // their choice: the header icon and Settings say so
            Assert.True(_service.ShowPrompt(true));

            await _service.StartSharingAsync(); // a restart of sharing that is on
            Assert.Null(_router.Channels.BroadcastChannel);
        }
        finally { await _service.StopSharingAsync(); }
    }

    // --- B1 / B2: broadcasting and answering requests are separate ---

    [Fact]
    public async Task RequestsEnabled_WithNoBroadcastChannel_KeepsRunning_SendsNothing_AndIsNotAnError()
    {
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, BroadcastPosition: false, PositionRequests: true)]);
        await _service.OnFixAsync(Home);

        Assert.Equal(PositionSendReason.None, await _service.EvaluateAndSendAsync(CancellationToken.None));

        VerifyPublished(0);
        Assert.True(_service.AnsweringRequestsOnly);
        Assert.False(_service.NoPositionChannel);
        Assert.Null(_service.LastError);
        Assert.Null(_service.LastSent);
    }

    [Fact]
    public async Task RequestsOnly_WhileSharing_StatusIsActive_NotError_AndTheBannerStaysAway()
    {
        _js.Permission = "granted";
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, false, true)]);
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        try
        {
            await _service.OnFixAsync(Home);
            await Task.Delay(100); // the loop has had its chance to (not) send

            Assert.Equal(LocationStatus.Active, _service.Status);
            Assert.Null(_service.LastError);
            Assert.NotNull(_own.Current); // requests are answered from this fix
            Assert.False(_service.ShowPrompt(false));
            VerifyPublished(0);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task SendNow_WithRequestsOnly_SaysNoChannelBroadcasts_WithoutBreakingSharing()
    {
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, false, true)]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SendOnceAsync());

        Assert.Equal(PositionChannelText.NoBroadcastChannel, ex.Message);
        Assert.Null(_service.LastError);
        VerifyPublished(0);
    }

    [Fact]
    public async Task BothSwitchesOffEverywhere_ReportsNoChannelSharesYourPosition()
    {
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, false, false), new ChannelConfig("Other", "AQ==", 12, false, false)]);
        await _service.OnFixAsync(Home);

        await _service.EvaluateAndSendAsync(CancellationToken.None);

        Assert.True(_service.NoPositionChannel);
        Assert.False(_service.AnsweringRequestsOnly);
        Assert.Equal(NoPositionChannelException.Text, _service.LastError);
        VerifyPublished(0);
    }

    [Fact]
    public async Task TurningOnBroadcast_AfterRequestsOnly_SendsAtOnce()
    {
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, false, true)]);
        await _service.OnFixAsync(Home);
        await _service.EvaluateAndSendAsync(CancellationToken.None);
        VerifyPublished(0);

        await _router.Channels.SetBroadcastAsync(0);

        Assert.Equal(PositionSendReason.Initial, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(1);
    }

    [Fact]
    public async Task EnablingRequestsAfterNoChannelError_ClearsTheError()
    {
        _js.Permission = "granted";
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, false, false)]);
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        try
        {
            await _service.OnFixAsync(Home);
            await WaitUntilAsync(() => _service.LastError == NoPositionChannelException.Text);

            await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, false, true)]);

            Assert.Null(_service.LastError);
            Assert.Equal(LocationStatus.Active, _service.Status);
        }
        finally { await _service.StopSharingAsync(); }
    }

    // --- OwnLocation: our own fix for the router and the map ---

    [Fact]
    public async Task OwnLocation_IsSetOnEveryFix_WhileSharing()
    {
        _js.Permission = "granted";
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        try
        {
            await _service.OnFixAsync(Home);
            Assert.Equal(new OwnFix(47.6, -122.3, 12.4, _time.GetUtcNow().UtcDateTime), _own.Current);

            _time.Advance(TimeSpan.FromSeconds(7));
            await _service.OnFixAsync(North111m);
            Assert.Equal(new OwnFix(47.601, -122.3, 12.4, _time.GetUtcNow().UtcDateTime), _own.Current);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task OwnLocation_StaysEmpty_WhenSharingIsOff()
    {
        await _service.OnFixAsync(Home); // a stray fix after the user turned location off

        Assert.Null(_own.Current);
    }

    [Fact]
    public async Task OwnLocation_IsClearedWhenTheUserTurnsLocationOff()
    {
        _js.Permission = "granted";
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        await _service.OnFixAsync(Home);
        Assert.NotNull(_own.Current);

        await _service.StopSharingAsync();

        Assert.Null(_own.Current);
    }

    [Fact]
    public async Task OwnLocation_IsClearedWhenTheBrowserDeniesLocation_AndSetAgainByTheNextFix()
    {
        _js.Permission = "granted";
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        try
        {
            await _service.OnFixAsync(Home);
            Assert.NotNull(_own.Current);

            _js.WatchError!("Location permission denied.");
            Assert.True(_service.IsBlocked);
            Assert.Null(_own.Current);

            await _service.OnFixAsync(North111m);
            Assert.NotNull(_own.Current);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task OwnLocation_IsClearedWhenThePermissionIsReadAsDenied()
    {
        _js.Permission = "granted";
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        try
        {
            await _service.OnFixAsync(Home);
            _js.Permission = "denied";

            await _service.RefreshPermissionAsync();

            Assert.Null(_own.Current);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task OwnLocation_IsNeverSet_WhenTheWatchCannotStart()
    {
        _js.FailWatch = true;

        await _service.StartSharingAsync();
        await _service.OnFixAsync(Home); // a late fix from a watch that never started

        Assert.False(_service.IsSharing);
        Assert.Null(_own.Current);
    }

    [Fact]
    public async Task OwnLocation_FollowsAnAskAgainThatSucceeds_OnlyWhileSharing()
    {
        await _service.RetryPermissionAsync(); // not sharing: a successful re-ask must not publish our position
        Assert.Null(_own.Current);

        _js.Permission = "granted";
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        try
        {
            await _service.RetryPermissionAsync();
            Assert.NotNull(_own.Current);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task AFailedResume_ShowsTheBanner_UntilAFixArrives()
    {
        _js.Permission = "granted";
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":true,\"EverEnabled\":true}");
        await _service.LoadAsync();
        try
        {
            Assert.False(_service.ShowPrompt(false)); // searching: nothing has failed yet
            _js.WatchError!("Timed out waiting for a location fix.");
            Assert.True(_service.ShowPrompt(false));
            _js.WatchError!("Location permission denied.");
            Assert.True(_service.ShowPrompt(false));

            await _service.OnFixAsync(Home);

            Assert.False(_service.ShowPrompt(false));
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task LoadAsync_SavedOn_AndGranted_StillResumes()
    {
        _js.Permission = "granted";
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":true,\"EverEnabled\":true}");

        await _service.LoadAsync();
        try
        {
            Assert.True(_service.IsSharing);
            Assert.False(_service.ShowPrompt(false));
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task LoadAsync_UserDisabledSharing_StaysOff()
    {
        _js.Permission = "granted";
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":false}");

        await _service.LoadAsync();

        Assert.False(_service.IsSharing);
    }

    [Fact]
    public async Task ConfiguredOptions_ProvideDefaults_AndSavedValuesWin()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new RelayMessenger.Client.Options.LocationSharingOptions
        {
            IntervalMinutes = 10, SmartEnabled = false, SmartMinDistanceMeters = 250, SmartMinIntervalSeconds = 60,
        });
        var router = new MessageRouterService(_mqtt.Object, new NodeService(NullLogger<NodeService>.Instance),
            new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance),
            TestChannels.WithLongFast(_storage.Object), NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        var service = new LocationSharingService(new GeolocationInterop(_js), router, _storage.Object, NullLogger<LocationSharingService>.Instance, _time, options);

        Assert.Equal(new PositionBroadcastSettings(10, false, 250, 60), service.Settings);

        var saved = new LocationSharingService(new GeolocationInterop(_js), router, _storage.Object, NullLogger<LocationSharingService>.Instance, _time, options);
        _storage.Setup(x => x.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":false,\"IntervalMinutes\":20,\"SmartEnabled\":true,\"SmartMinDistanceMeters\":50,\"SmartMinIntervalSeconds\":90}");
        await saved.LoadAsync();
        Assert.Equal(new PositionBroadcastSettings(20, true, 50, 90), saved.Settings);
    }

    [Fact]
    public async Task StopSharingAsync_PersistsDisabled()
    {
        await _service.StopSharingAsync();

        Assert.False(_service.IsSharing);
        _storage.Verify(s => s.SetItemAsync("location_sharing", It.Is<string>(j => j.Contains("\"Enabled\":false"))), Times.Once);
    }

    [Fact]
    public async Task StartSharingAsync_PersistsEnabled_OnTheFirstFix()
    {
        await _service.StartSharingAsync();
        try
        {
            Assert.True(_service.IsSharing);
            _storage.Verify(s => s.SetItemAsync("location_sharing", It.Is<string>(j => j.Contains("\"Enabled\":true"))), Times.Never);
            await _service.OnFixAsync(Home);
            _storage.Verify(s => s.SetItemAsync("location_sharing", It.Is<string>(j => j.Contains("\"Enabled\":true"))), Times.Once);
        }
        finally
        {
            await _service.StopSharingAsync();
        }
    }

    [Fact]
    public void Status_IsOff_Initially()
    {
        Assert.Equal(LocationStatus.Off, _service.Status);
    }

    [Fact]
    public async Task Status_SearchingThenActive_WhileSharing()
    {
        await _service.StartSharingAsync();
        try
        {
            Assert.Equal(LocationStatus.Searching, _service.Status);
            await _service.OnFixAsync(Home);
            Assert.Equal(LocationStatus.Active, _service.Status);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task Denied_MarksBlocked_AndALaterFixClearsIt()
    {
        _js.FailWith = "Location permission denied.";
        await Assert.ThrowsAnyAsync<Exception>(() => _service.SendOnceAsync());
        Assert.Equal(LocationStatus.Blocked, _service.Status);

        await _service.OnFixAsync(Home);
        Assert.False(_service.IsBlocked);
        Assert.Null(_service.LastError);
    }

    [Fact]
    public async Task RetryPermission_Succeeds_ClearsBlock()
    {
        _js.FailWith = "Location permission denied.";
        await Assert.ThrowsAnyAsync<Exception>(() => _service.SendOnceAsync());
        _js.FailWith = null; // the user allowed it in the prompt

        Assert.True(await _service.RetryPermissionAsync());
        Assert.False(_service.IsBlocked);
        Assert.Equal(LocationStatus.Off, _service.Status);
        Assert.Equal(Home, _service.LatestFix);
    }

    [Fact]
    public async Task RetryPermission_StillDenied_StaysBlocked()
    {
        _js.FailWith = "Location permission denied.";
        _js.Permission = "denied";

        Assert.False(await _service.RetryPermissionAsync());
        Assert.Equal(LocationStatus.Blocked, _service.Status);
    }

    [Fact]
    public async Task DenialReported_OnlyAfterARequestIsRefused_NotFromTheStateAtLoad()
    {
        _js.Permission = "denied";
        await _service.RefreshPermissionAsync();
        Assert.True(_service.IsBlocked);
        Assert.False(_service.DenialReported);

        _js.FailWith = "Location permission denied.";
        await _service.RetryPermissionAsync();
        Assert.True(_service.DenialReported);
    }

    [Fact]
    public async Task RefreshPermission_FollowsTheBrowserPermission()
    {
        _js.Permission = "denied";
        await _service.RefreshPermissionAsync();
        Assert.True(_service.IsBlocked);

        _js.Permission = "granted";
        await _service.RefreshPermissionAsync();
        Assert.False(_service.IsBlocked);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class LocationJsRuntime : IJSRuntime
    {
        private static void InvokeWatchError(object reference, string message)
        {
            var value = reference.GetType().GetProperty("Value")!.GetValue(reference)!;
            value.GetType().GetMethod("OnPositionError")!.Invoke(value, [message]);
        }

        public string Permission { get; set; } = "prompt";
        /// <summary>When set, getCurrentPosition fails with this message.</summary>
        public string? FailWith { get; set; }
        public bool WatchStarted { get; private set; }
        /// <summary>When set, starting the watch throws.</summary>
        public bool FailWatch { get; set; }
        public Action<string>? OnInvoke { get; set; }
        /// <summary>The watch's error callback as the app registered it.</summary>
        public Action<string>? WatchError { get; private set; }

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, CancellationToken.None, args);

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            OnInvoke?.Invoke(identifier);
            if (identifier == "relayMessenger.geolocation.watchPosition")
            {
                if (FailWatch) throw new JSException("watch failed");
                WatchStarted = true;
                if (args is { Length: > 0 } && args[0] is not null)
                    WatchError = msg => InvokeWatchError(args[0]!, msg);
            }
            if (identifier == "relayMessenger.geolocation.getCurrentPosition" && FailWith is not null)
                throw new JSException(FailWith);
            object? result = identifier switch
            {
                "relayMessenger.geolocation.getCurrentPosition" => Home,
                "relayMessenger.geolocation.watchPosition" => 1,
                "relayMessenger.geolocation.permissionState" => Permission,
                _ => default(T),
            };
            return ValueTask.FromResult((T)result!);
        }
    }
}
