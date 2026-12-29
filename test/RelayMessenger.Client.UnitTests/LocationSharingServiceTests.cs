using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class LocationSharingServiceTests
{
    private static readonly GeoPosition Home = new(47.6000, -122.3000, 12.4);
    // ~111 m north of Home (0.001 deg latitude).
    private static readonly GeoPosition North111m = new(47.6010, -122.3000, 12.4);
    // ~11 m north of Home: GPS jitter, below the default 100 m threshold.
    private static readonly GeoPosition North11m = new(47.6001, -122.3000, 12.4);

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
        var nodes = new NodeService(NullLogger<NodeService>.Instance);
        var identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        var channels = TestChannels.WithLongFast(_storage.Object).OnBroadcast();
        _storage.Invocations.Clear();
        _router = new MessageRouterService(_mqtt.Object, nodes, identity, channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        _service = new LocationSharingService(new GeolocationInterop(_js), _router, _storage.Object, NullLogger<LocationSharingService>.Instance, _time, ownLocation: _own);
    }

    /// <summary>The positions sent on LongFast, the first of them preceded by our NodeInfo there.</summary>
    private void VerifyPublished(int positions)
        => _mqtt.Verify(m => m.PublishAsync(It.Is<string>(t => t.StartsWith("msh/US/2/e/LongFast/")), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()),
            Times.Exactly(positions == 0 ? 0 : positions + 1));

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
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("not connected"));
        await _service.OnFixAsync(Home);

        Assert.Equal(PositionSendReason.Initial, await _service.EvaluateAndSendAsync(CancellationToken.None));
        Assert.Null(_service.LastError);
        Assert.Equal(2, _router.QueuedCount); // our NodeInfo, then the position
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
        Assert.NotNull(_service.Bar);
        Assert.False(_js.WatchStarted);
        _storage.Verify(s => s.SetItemAsync("location_sharing", It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task TheRedBarsX_HidesItForThisVisitOnly_NothingIsSaved()
    {
        await _service.LoadAsync(); // LongFast broadcasts
        Assert.True(_service.Bar?.Problem);

        await _service.DismissBarAsync();

        Assert.Null(_service.Bar);
        _storage.Verify(s => s.SetItemAsync(It.Is<string>(k => k.StartsWith("location_")), It.IsAny<string>()), Times.Never);
        // the next load (a new service) shows it again: see LoadAsync_FirstRun_NeverStartsSharing_AndOffersThePrompt
    }

    [Fact]
    public async Task TheGreenBarsX_HidesItForGood_UntilAChannelWantsTheLocation()
    {
        var saved = Saved();
        await Share(Own(13, false, false));
        await _service.LoadAsync();
        Assert.False(_service.Bar?.Problem);
        await _service.DismissBarAsync();
        Assert.Null(_service.Bar);
        Assert.Equal("1", saved["location_info_dismissed"]);

        var next = Reopened();
        await next.LoadAsync();
        Assert.Null(next.Bar);
        await Share(Own(13, false, true));
        Assert.True(next.Bar?.Problem); // red, though the green one was dismissed
        Assert.True(_service.Bar?.Problem); // in the same visit too
    }

    [Fact]
    public async Task TheBarStays_WhileAStartIsUnderWay_SoAFailureDoesNotMoveThePage()
    {
        await Share(Own(13, false, true));
        await _service.LoadAsync();
        var before = _service.Bar;
        Assert.NotNull(before);
        var seen = new List<(LocationBarState?, bool)>();
        _service.OnChanged += () => seen.Add((_service.Bar, _service.ShowBlockedHelp));

        await _service.StartSharingAsync();
        Assert.Equal(before, _service.Bar);
        _js.WatchError!("Location permission denied.");
        Assert.True(_service.ShowBlockedHelp);
        await _service.StartSharingAsync(); // a second try: the help for the blocked site stays as well
        Assert.True(_service.ShowBlockedHelp);
        Assert.All(seen, x => Assert.NotNull(x.Item1));

        await _service.OnFixAsync(Home);
        Assert.Null(_service.Bar);
        Assert.False(_service.ShowBlockedHelp);
        await _service.StopSharingAsync();
    }


    [Fact]
    public async Task StartSharing_MarksEverEnabled_OnceAFixArrives_SoThePromptStaysGone_EvenAfterTurningOff()
    {
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        Assert.Equal(LocationSignal.Looking, _service.Signal); // nothing has worked yet
        await _service.OnFixAsync(Home);
        await _service.StopSharingAsync();

        Assert.False(_service.IsSharing);
        Assert.True(_service.EverEnabled);
        Assert.Null(_service.Bar);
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
        _js.FailWith = "User denied Geolocation"; // a denied browser answers a one-off request the same way
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        _js.WatchError!("User denied Geolocation"); // the browser's answer arrives after the watch started

        Assert.Equal(LocationStatus.Blocked, _service.Status);
        Assert.False(_service.IsSharing); // the switch is off again, to be tried anew
        Assert.Equal(LocationSignal.Problem, _service.Signal);
        Assert.False(_service.EverEnabled);
        Assert.NotNull(_service.Bar);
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
        Assert.NotNull(_service.Bar);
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
            Assert.Equal(LocationSignal.Looking, _service.Signal); // it worked a moment ago
            Assert.Null(_service.Bar);
            _time.Advance(LocationSharingService.DropoutGrace);
            Assert.Equal(LocationSignal.Problem, _service.Signal);
            Assert.True(_service.IsSharing); // and goes on trying
            Assert.NotNull(_service.Bar);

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
        Assert.NotNull(_service.Bar);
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
        Assert.Null(_service.Bar);

        // a later visit: still opted out
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":false,\"EverEnabled\":false,\"OptedOut\":true}");
        var next = new LocationSharingService(new GeolocationInterop(_js), _router, _storage.Object, NullLogger<LocationSharingService>.Instance, _time);
        await next.LoadAsync();
        Assert.Null(next.Bar);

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

    // --- B1 / B2: broadcasting and answering requests are separate ---

    [Fact]
    public async Task RequestsEnabled_WithNoBroadcastChannel_KeepsRunning_SendsNothing_AndIsNotAnError()
    {
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, BroadcastPosition: false, PositionRequests: true).OnAir(0)]);
        await _service.OnFixAsync(Home);

        Assert.Equal(PositionSendReason.None, await _service.EvaluateAndSendAsync(CancellationToken.None));

        VerifyPublished(0);
        Assert.Null(_service.LastError);
        Assert.Null(_service.LastSent);
    }

    [Fact]
    public async Task RequestsOnly_WhileSharing_StatusIsActive_NotError_AndTheBannerStaysAway()
    {
        _js.Permission = "granted";
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, false, true).OnAir(0)]);
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        try
        {
            await _service.OnFixAsync(Home);
            await WaitUntilAsync(() => _service.LoopAsleep); // the loop has had its chance to (not) send

            Assert.Equal(LocationStatus.Active, _service.Status);
            Assert.Null(_service.LastError);
            Assert.NotNull(_own.Current); // requests are answered from this fix
            Assert.Null(_service.Bar);
            VerifyPublished(0);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task SendNow_WithRequestsOnly_SaysNoChannelBroadcasts_WithoutBreakingSharing()
    {
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, false, true).OnAir(0)]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SendOnceAsync());

        Assert.Equal(PositionChannelText.NoBroadcastChannel, ex.Message);
        Assert.Null(_service.LastError);
        VerifyPublished(0);
    }

    [Fact]
    public async Task TurningOnBroadcast_AfterRequestsOnly_SendsAtOnce()
    {
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, false, true).OnAir(0)]);
        await _service.OnFixAsync(Home);
        await _service.EvaluateAndSendAsync(CancellationToken.None);
        VerifyPublished(0);

        await _router.Channels.SetBroadcastAsync("LongFast");

        Assert.Equal(PositionSendReason.Initial, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(1);
    }

    [Fact]
    public async Task InAChannelTheUserSendsDirectIn_ThePositionGoesToItsWebApps_AndSwitchingToBroadcastSendsItAtOnce()
    {
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        await _router.Channels.SetModeAsync("LongFast", RelayMessenger.Client.Services.Direct.DeliveryMode.Direct);
        await _service.OnFixAsync(Home);

        Assert.Equal(PositionSendReason.Initial, await _service.EvaluateAndSendAsync(CancellationToken.None));
        Assert.Equal(PositionSendReason.None, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(0);
        _mqtt.Verify(m => m.PublishWebAsync(It.Is<string>(t => t.StartsWith("web/1/ch/pos/")), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);

        _time.Advance(TimeSpan.FromSeconds(31)); // a change waits this long after the last send
        await _router.Channels.SetModeAsync("LongFast", RelayMessenger.Client.Services.Direct.DeliveryMode.Broadcast);
        Assert.Equal(PositionSendReason.Changed, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(1);
    }

    /// <summary>Finding of 2026-12-28: the last place went on going out with the time now, by itself and with a link, after the browser had stopped allowing location.</summary>
    [Fact]
    public async Task OnceTheBrowserAllowsNoLocation_TheLastPlaceIsNotToldAnyMore()
    {
        _js.Permission = "granted";
        await _service.StartSharingAsync();
        try
        {
            int Sent() => _mqtt.Invocations.ToArray().Count(i => i.Method.Name == nameof(IMqttService.PublishAsync));
            await _service.OnFixAsync(Home);
            for (var i = 0; i < 300 && Sent() < 2; i++) await Task.Delay(10); // by itself: our NodeInfo, then the place
            Assert.Equal(2, Sent());
            _js.WatchError!("User denied Geolocation");
            Assert.True(_service.IsBlocked);

            await _service.SendLatestAsync("LongFast"); // a link is made
            for (var i = 0; i < 3; i++)
            {
                _time.Advance(TimeSpan.FromMinutes(6));
                Assert.Equal(PositionSendReason.None, await _service.EvaluateAndSendAsync(CancellationToken.None));
                await Task.Delay(30); // the loop's own turn
            }
            Assert.Equal(2, Sent());
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task APlaceOverAMinuteOld_IsNotSentAsWhereWeAre_ButANewOneIfTheBrowserHasIt()
    {
        await _service.OnFixAsync(North111m);
        await _service.EvaluateAndSendAsync(CancellationToken.None);
        VerifyPublished(1);

        _time.Advance(TimeSpan.FromMinutes(6)); // the interval is over
        _js.FailWith = "Timeout expired";
        Assert.Equal(PositionSendReason.None, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(1);
        Assert.Null(_service.LastError); // the watch reports its own errors; this one is tried again

        _js.FailWith = null;
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(PositionSendReason.Interval, await _service.EvaluateAndSendAsync(CancellationToken.None));
        VerifyPublished(2);
        Assert.Equal(Home, _service.LastSent); // the place the browser gave just now
    }

    [Fact]
    public async Task SendLatest_SendsTheKnownLocationNow_ButOnlyToTheChannelThatSharesIt()
    {
        int Sent() => _mqtt.Invocations.ToArray().Count(i => i.Method.Name == nameof(IMqttService.PublishWebAsync) && ((string)i.Arguments[0]).StartsWith("web/1/ch/pos/"));
        _js.Permission = "granted";
        _mqtt.SetupGet(m => m.IsConnected).Returns(true);
        await _router.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", 13, BroadcastPosition: true), new ChannelConfig("Quiet", "AQ==")]);
        await _service.SendLatestAsync("LongFast"); // location is off
        await _service.StartSharingAsync();
        try
        {
            await _service.SendLatestAsync("LongFast"); // no location yet
            Assert.Equal(0, Sent());
            await _service.OnFixAsync(Home);
            for (var i = 0; i < 200 && Sent() < 1; i++) await Task.Delay(10); // the first one goes out by itself
            await _service.SendLatestAsync("Quiet");
            Assert.Equal(1, Sent());
            await _service.SendLatestAsync("LongFast");
            for (var i = 0; i < 200 && Sent() < 2; i++) await Task.Delay(10);
            Assert.Equal(2, Sent());
            Assert.Null(_service.LastError);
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
    public async Task TurningLocationOff_Works_WhenItCannotBeSaved()
    {
        _js.Permission = "granted";
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        await _service.OnFixAsync(Home);
        _storage.Setup(s => s.SetItemAsync(LocationSharingService.StorageKey, It.IsAny<string>())).ThrowsAsync(new Microsoft.JSInterop.JSException("quota"));

        await _service.StopSharingAsync();

        Assert.False(_service.IsSharing);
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
    public async Task AFailedResume_ShowsTheBanner_UntilAFixArrives()
    {
        _js.Permission = "granted";
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":true,\"EverEnabled\":true}");
        await _service.LoadAsync();
        try
        {
            Assert.Null(_service.Bar); // searching: nothing has failed yet
            _js.WatchError!("Timed out waiting for a location fix.");
            Assert.Null(_service.Bar); // still looking
            _js.WatchError!("Location permission denied.");
            Assert.NotNull(_service.Bar);

            await _service.OnFixAsync(Home);

            Assert.Null(_service.Bar);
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
            Assert.Null(_service.Bar);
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
            TestChannels.WithLongFast(_storage.Object).OnBroadcast(), NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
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
        var located = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _js.HoldCurrentPosition = located.Task; // the browser takes its time for a first fix, as it does
        await _service.StartSharingAsync();
        try
        {
            Assert.Equal(LocationStatus.Searching, _service.Status);
            await _service.OnFixAsync(Home);
            Assert.Equal(LocationStatus.Active, _service.Status);
        }
        finally { located.SetResult(); await _service.StopSharingAsync(); }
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
        for (var i = 0; i < 1000 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    // ---- After a save, a reload or a wake: the last broadcast per channel decides ----

    private const string OwnKey = "slKH6EEjI7j/MoID7GWIqA==";

    private static ChannelConfig Chan(string name, int bits, bool broadcast) => new(name, OwnKey, bits, broadcast, true);

    private Task<PositionSendReason> Due() => _service.EvaluateAndSendAsync(CancellationToken.None);

    private int Sends() => _mqtt.Invocations.Count(i => i.Method.Name == nameof(IMqttService.PublishAsync));

    /// <summary>Real storage under the mock, so a second service can be "the app opened again".</summary>
    private Dictionary<string, string> Saved()
    {
        var saved = new Dictionary<string, string>();
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Callback<string, string>((k, v) => saved[k] = v).Returns(Task.CompletedTask);
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => saved.GetValueOrDefault(k));
        return saved;
    }

    private LocationSharingService Reopened()
        => new(new GeolocationInterop(new LocationJsRuntime()), _router, _storage.Object, NullLogger<LocationSharingService>.Instance, _time, ownLocation: new OwnLocation());

    [Theory]
    [InlineData(32)] // approximate to precise
    [InlineData(11)] // and to rougher
    public async Task ChangingThePrecision_SendsAtOnce(int bits)
    {
        await _router.Channels.SaveAsync([Chan("Hike", 13, true).OnAir(0)]);
        await _service.OnFixAsync(Home);
        Assert.Equal(PositionSendReason.Initial, await Due());
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(PositionSendReason.None, await Due());

        await _router.Channels.SaveAsync([Chan("Hike", bits, true).OnAir(0)]);

        Assert.Equal(PositionSendReason.Changed, await Due());
        Assert.Equal(PositionSendReason.None, await Due());
        Assert.Equal(3, Sends()); // our NodeInfo on Hike, then two positions
    }

    [Fact]
    public async Task SeveralChangesInARow_SendOnlyTheLast_HalfAMinuteAfterTheOneBefore()
    {
        await _service.UpdateSettingsAsync(_service.Settings with { SmartMinIntervalSeconds = 3600 }); // a long smart interval does not hold a change back
        await _router.Channels.SaveAsync([Chan("Hike", 13, true).OnAir(0)]);
        await _service.OnFixAsync(Home);
        await Due();
        await _router.Channels.SaveAsync([Chan("Hike", 14, true).OnAir(0)]);
        Assert.Equal(PositionSendReason.None, await Due());
        await _router.Channels.SaveAsync([Chan("Hike", 32, true).OnAir(0)]);
        _time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(PositionSendReason.None, await Due());
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(PositionSendReason.Changed, await Due());
        Assert.Equal(3, Sends()); // our NodeInfo on Hike, then two positions
    }

    [Fact]
    public async Task MovingTheBroadcast_SendsOnTheNewChannel_AndNotAgainOnTheOldOneWithinTheInterval()
    {
        await _router.Channels.SaveAsync([Chan("Hike", 13, true).OnAir(0), Chan("Camp", 13, false).OnAir(1)]);
        await _service.OnFixAsync(Home);
        await Due();
        _time.Advance(TimeSpan.FromMinutes(1));

        await _router.Channels.SaveAsync([Chan("Hike", 13, false).OnAir(0), Chan("Camp", 13, true).OnAir(1)]);
        Assert.Equal(PositionSendReason.Changed, await Due());
        _time.Advance(TimeSpan.FromMinutes(1));
        await _router.Channels.SaveAsync([Chan("Hike", 13, true).OnAir(0), Chan("Camp", 13, false).OnAir(1)]);
        Assert.Equal(PositionSendReason.None, await Due()); // Hike has it from two minutes ago
        _time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(PositionSendReason.Interval, await Due());
    }

    [Fact]
    public async Task OpenedAgain_WithinTheInterval_AndNotMoved_SendsNothing_UntilTheIntervalIsOver()
    {
        var saved = Saved();
        await _router.Channels.SaveAsync([Chan("Hike", 13, true).OnAir(0)]);
        await _service.OnFixAsync(Home);
        await Due();
        Assert.True(saved.ContainsKey("position_sent"));
        Assert.DoesNotContain(OwnKey, saved["position_sent"]);

        _time.Advance(TimeSpan.FromMinutes(2));
        var again = Reopened();
        await again.OnFixAsync(North11m);
        Assert.Equal(PositionSendReason.None, await again.EvaluateAndSendAsync(CancellationToken.None));
        Assert.NotNull(again.LastSentUtc);
        _time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(PositionSendReason.Interval, await again.EvaluateAndSendAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OpenedAgain_AfterMovingFarEnough_SendsPerSmartPosition()
    {
        Saved();
        await _router.Channels.SaveAsync([Chan("Hike", 13, true).OnAir(0)]);
        await _service.OnFixAsync(Home);
        await Due();
        _time.Advance(TimeSpan.FromSeconds(31));

        var again = Reopened();
        await again.UpdateSettingsAsync(again.Settings with { SmartEnabled = false });
        await again.OnFixAsync(North111m);
        Assert.Equal(PositionSendReason.None, await again.EvaluateAndSendAsync(CancellationToken.None));
        await again.UpdateSettingsAsync(again.Settings with { SmartEnabled = true });
        Assert.Equal(PositionSendReason.Moved, await again.EvaluateAndSendAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ClosedRightAfterSavingAPrecision_TheNextOpenSendsIt()
    {
        Saved();
        await _router.Channels.SaveAsync([Chan("Hike", 13, true).OnAir(0)]);
        await _service.OnFixAsync(Home);
        await Due();
        _time.Advance(TimeSpan.FromSeconds(10));
        await _router.Channels.SaveAsync([Chan("Hike", 32, true).OnAir(0)]);
        Assert.Equal(PositionSendReason.None, await Due()); // too soon, and then the app is closed

        _time.Advance(TimeSpan.FromMinutes(1));
        var again = Reopened();
        await again.OnFixAsync(Home);
        Assert.Equal(PositionSendReason.Changed, await again.EvaluateAndSendAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ABroadcastTheRelayNeverGot_IsNotRemembered()
    {
        var saved = Saved();
        _mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("not connected"));
        await _service.OnFixAsync(Home);
        Assert.Equal(PositionSendReason.Initial, await Due());
        Assert.False(saved.ContainsKey("position_sent"));
        Assert.Equal(PositionSendReason.Initial, await Reopened().EvaluateAndSendAsync(CancellationToken.None));
    }

    [Fact]
    public async Task BackInFront_TakesANewFix_AndSendsOnlyWhatTheRulesSay()
    {
        await _service.StartSharingAsync();
        await _service.OnFixAsync(North111m);
        await WaitUntilAsync(() => Sends() == 2); // our NodeInfo, then the position
        await WaitUntilAsync(() => _service.LoopAsleep); // the loop, on its own thread here, is asleep again
        await _service.OnFixAsync(North111m);
        await _service.CheckNowAsync(); // the fix is new: nothing is asked
        Assert.Equal(North111m, _service.LatestFix);
        await WaitUntilAsync(() => _service.LoopAsleep); // done with that wake before the clock moves

        _time.Advance(TimeSpan.FromMinutes(2)); // slept, and now at Home, 111 m away
        await _service.CheckNowAsync();
        await WaitUntilAsync(() => Sends() == 3);
        await WaitUntilAsync(() => _service.LastSent is not null && _service.LastSent != North111m); // set once the publish returned
        Assert.Equal(Home, _service.LastSent);
        await _service.StopSharingAsync();
        _time.Advance(TimeSpan.FromMinutes(10));
        await _service.CheckNowAsync();
        Assert.Equal(3, Sends());
    }

    // ---- The header pin, the bar and the pull start ----

    private Task Share(params ChannelConfig[] channels) => _router.Channels.SaveAsync(channels.ToList());
    private static ChannelConfig Own(int bits, bool broadcast, bool requests) => new("Hike", "slKH6EEjI7j/MoID7GWIqA==", bits, broadcast, requests, Number: 1, Mode: DeliveryMode.Broadcast);

    [Theory]
    [InlineData(32, true, true, LocationReach.Precise, "pos-precise", "pos-precise-off")]
    [InlineData(13, true, true, LocationReach.Broadcast, "bi-geo-alt-fill", "pos-fill-off")]
    [InlineData(32, false, true, LocationReach.Requests, "bi-geo-alt", "pos-off")]
    [InlineData(32, false, false, LocationReach.None, "bi-geo-alt", "pos-off")]
    public async Task ThePinsShape_IsTheMostAnyChannelShares_CrossedOutWhenSwitchedOff(int bits, bool broadcast, bool requests, LocationReach reach, string icon, string off)
    {
        await Share(new ChannelConfig("Quiet", "AQ==", 13), Own(bits, broadcast, requests));
        Assert.Equal(reach, LocationPin.Reach(_router.Channels));
        foreach (var signal in new[] { LocationSignal.Working, LocationSignal.Looking, LocationSignal.Problem }) Assert.Equal(icon, LocationPin.Icon(signal, reach));
        Assert.Equal(off, LocationPin.Icon(LocationSignal.Off, reach));
    }

    [Fact]
    public async Task ANewUser_IsToldWhenAChannelWantsTheirLocation_AndOnlyInvitedWhenNoneDoes()
    {
        await Share(Own(13, false, false));
        await _service.LoadAsync();
        Assert.Equal(LocationSignal.Off, _service.Signal); // grey, with the green bar
        Assert.NotNull(_service.Bar);

        await Share(Own(13, false, true)); // switched on in its settings
        Assert.Equal(LocationSignal.Problem, _service.Signal); // red
        Assert.NotNull(_service.Bar);
    }

    [Fact]
    public async Task SwitchedOffOnPurpose_IsGrey_WithoutABar_WhateverTheChannelsShare()
    {
        await Share(Own(32, true, true));
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        await _service.OnFixAsync(Home);
        Assert.Equal(LocationSignal.Working, _service.Signal);

        await _service.StopSharingAsync();

        Assert.Equal(LocationSignal.Off, _service.Signal);
        Assert.Null(_service.Bar);
    }

    [Fact]
    public async Task RemovingTheBroadcastChannel_IsNoError()
    {
        await Share(new ChannelConfig("Quiet", "AQ==", 13), Own(13, true, true));
        await _service.StartSharingAsync();
        try
        {
            await _service.OnFixAsync(Home);
            await Share(new ChannelConfig("Quiet", "AQ==", 13));
            Assert.Equal(PositionSendReason.None, await _service.EvaluateAndSendAsync(CancellationToken.None));
            Assert.Null(_service.LastError);
            Assert.Equal(LocationSignal.Working, _service.Signal);
            Assert.Equal("bi-geo-alt", LocationPin.Icon(_service.Signal, LocationPin.Reach(_router.Channels)));
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SendOnceAsync());
            Assert.Equal(PositionChannelText.NoChannel, ex.Message);
            Assert.Null(_service.LastError);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Theory]
    [InlineData("Location permission denied.", "Your browser blocks location")]
    [InlineData(LocationHelp.PositionUnavailableText, "Check that location services are on. Then turn this on again.")]
    [InlineData("Timed out waiting for a location fix.", "Timed out")]
    public async Task APullStartThatFails_SwitchesOffAgain_SaysWhy_AndCanBeTriedAnew(string error, string note)
    {
        await Share(Own(13, false, true)); // nothing to broadcast: only the watch asks
        await _service.LoadAsync();
        await _service.StartSharingAsync();
        Assert.Equal((true, LocationSignal.Looking), (_service.IsSharing, _service.Signal)); // on and yellow

        _js.WatchError!(error);

        Assert.Equal((false, LocationSignal.Problem), (_service.IsSharing, _service.Signal)); // off and red
        Assert.Contains(note, LocationPin.SwitchNote(_service.Signal, _service.Status, _service.IsSharing, false, _service.LastError, _service.Availability));
        Assert.False(_service.OptedOut);

        await _service.StartSharingAsync();
        try
        {
            Assert.Equal((true, LocationSignal.Looking), (_service.IsSharing, _service.Signal));
            await _service.OnFixAsync(Home);
            Assert.Equal((true, LocationSignal.Working), (_service.IsSharing, _service.Signal));
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task ASavedOn_WithTheDevicesLocationOff_IsRed_AndGoesOnTrying()
    {
        _js.Permission = "granted";
        await Share(Own(13, false, true));
        _storage.Setup(s => s.GetItemAsync("location_sharing")).ReturnsAsync("{\"Enabled\":true,\"EverEnabled\":true}");
        await _service.LoadAsync();
        try
        {
            _js.WatchError!(LocationHelp.PositionUnavailableText);
            Assert.Equal((true, LocationSignal.Problem), (_service.IsSharing, _service.Signal));
            await _service.OnFixAsync(Home);
            Assert.Equal(LocationSignal.Working, _service.Signal);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task BlockedWhileSharing_AllowedInTheBrowsersSettings_StartsAgainOnReturn()
    {
        await Share(Own(13, false, true));
        await _service.StartSharingAsync();
        await _service.OnFixAsync(Home);
        _js.WatchError!("Location permission denied.");
        _js.Permission = "denied";
        await _service.CheckNowAsync();
        Assert.Equal((true, LocationSignal.Problem), (_service.IsSharing, _service.Signal));

        _js.Permission = "granted";
        await _service.CheckNowAsync();
        Assert.Equal((true, LocationSignal.Looking), (_service.IsSharing, _service.Signal));
        await _service.StopSharingAsync();
    }

    [Fact]
    public async Task AChannelThatSharesPosition_AsksForLocation_OnlyWhileItDoesNotWork()
    {
        await _service.LoadAsync();
        _service.AskIfNeeded(Own(13, false, false));
        Assert.Null(_service.AskFor);

        _service.AskIfNeeded(Own(32, true, true));
        Assert.Equal("Hike", _service.AskFor?.Name);
        _service.CloseAsk();
        Assert.Null(_service.AskFor);

        await _service.StartSharingAsync();
        await _service.OnFixAsync(Home);
        _service.AskIfNeeded(Own(32, true, true));
        Assert.Null(_service.AskFor); // works already

        await _service.StopSharingAsync(); // off on purpose: the new channel wants it all the same
        _service.AskIfNeeded(Own(13, false, true));
        Assert.NotNull(_service.AskFor);
    }

    [Fact]
    public async Task LettingAChannelShare_TurnsNothingRed_UntilTheUserTries_AlsoAfterAReload()
    {
        var saved = Saved();
        await Share(Own(13, false, false));
        await _service.LoadAsync();
        var signals = new List<LocationSignal>();
        _service.OnChanged += () => signals.Add(_service.Signal);

        _service.BeforeSharing();
        await Share(Own(13, false, true));
        _service.AskIfNeeded(Own(13, false, true));
        Assert.NotNull(_service.AskFor);
        _service.CloseAsk(); // Skip

        Assert.All(signals, s => Assert.Equal(LocationSignal.Off, s));
        Assert.False(_service.Bar?.Problem); // still the green one
        var next = Reopened();
        await next.LoadAsync();
        Assert.Equal((LocationSignal.Off, false), (next.Signal, next.Bar?.Problem));

        await _service.StartSharingAsync(); // Enable
        _js.WatchError!("Location permission denied.");
        Assert.Equal((LocationSignal.Problem, true), (_service.Signal, _service.Bar?.Problem));
        Assert.Equal("0", saved["location_skipped"]);
        var later = Reopened();
        await later.LoadAsync();
        Assert.Equal(LocationSignal.Problem, later.Signal);
    }

    [Fact]
    public async Task AddingAChannel_WhileThePinIsRed_LeavesItRed_AndAddingOneThatSharesNothingChangesNothing()
    {
        await _service.LoadAsync(); // LongFast broadcasts, location never set up: red
        _service.BeforeSharing();
        _service.AskIfNeeded(Own(13, false, true));
        _service.CloseAsk();
        Assert.Equal(LocationSignal.Problem, _service.Signal);

        await Share(Own(13, false, false));
        Assert.Equal(LocationSignal.Off, _service.Signal);
        _service.BeforeSharing();
        _service.AskIfNeeded(Own(13, false, false));
        await Share(Own(13, false, true)); // later, in the editor
        Assert.Equal(LocationSignal.Problem, _service.Signal);
    }

    [Fact]
    public void TheQuestion_SaysWhatTheChannelDoesWithTheLocation()
    {
        Assert.StartsWith("\"Hike\" is set to share your precise position, but", LocationPin.AskText(Own(32, true, true)));
        Assert.StartsWith("\"Hike\" is set to answer requests for your approximate position, but", LocationPin.AskText(Own(13, false, true)));
    }

    [Fact]
    public void TheBar_SaysWhatIsWrong()
    {
        string Bar(LocationSignal s, LocationStatus st, bool on = false, LocationAvailability a = LocationAvailability.Available) => LocationPin.BarText(s, st, on, a);
        Assert.Equal("You can share your location on the map.", Bar(LocationSignal.Off, LocationStatus.Off));
        Assert.Equal("You're not sharing your location.", Bar(LocationSignal.Problem, LocationStatus.Off));
        Assert.Contains("blocks location", Bar(LocationSignal.Problem, LocationStatus.Blocked));
        Assert.Contains("off or unavailable", Bar(LocationSignal.Problem, LocationStatus.Unavailable, true));
        Assert.Contains("Can't find", Bar(LocationSignal.Problem, LocationStatus.Error, true));
        Assert.Contains("HTTPS", Bar(LocationSignal.Problem, LocationStatus.Off, false, LocationAvailability.Insecure));
    }

    [Fact]
    public async Task AShareFix_AsksTheBrowser_AndChangesNothing()
    {
        var result = await _service.GetShareFixAsync();

        Assert.NotNull(result.Fix);
        Assert.Equal(Home, result.Fix);
        Assert.Equal(1, _js.CurrentPositionCalls);
        Assert.False(_js.WatchStarted);
        Assert.False(_service.IsSharing);
        Assert.False(_service.EverEnabled);
        Assert.Null(_service.LatestFix);
        Assert.Null(_service.LastSent);
        Assert.Null(_service.LastError);
        Assert.Equal(LocationStatus.Off, _service.Status);
        Assert.Null(_own.Current);
        _storage.Verify(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _mqtt.Verify(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, _router.QueuedCount);
    }

    [Fact]
    public async Task AFreshSharingFix_IsReusedForAShare_WithoutTheBrowser()
    {
        await _service.StartSharingAsync();
        try
        {
            await _service.OnFixAsync(North111m);
            _time.Advance(LocationSharingService.MaxFixAge);
            var calls = _js.CurrentPositionCalls;

            var result = await _service.GetShareFixAsync();

            Assert.Equal(North111m, result.Fix);
            Assert.Equal(calls, _js.CurrentPositionCalls);
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task AStaleSharingFix_IsNotUsedForAShare_TheBrowserIsAsked_AndSharingKeepsItsFix()
    {
        await _service.StartSharingAsync();
        try
        {
            await _service.OnFixAsync(North111m);
            _time.Advance(LocationSharingService.MaxFixAge + TimeSpan.FromSeconds(1));
            var calls = _js.CurrentPositionCalls;

            var result = await _service.GetShareFixAsync();

            Assert.Equal(Home, result.Fix);
            Assert.Equal(calls + 1, _js.CurrentPositionCalls);
            Assert.Equal(North111m, _service.LatestFix); // the share's fix is not sharing's
        }
        finally { await _service.StopSharingAsync(); }
    }

    [Fact]
    public async Task AShareFix_WithSharingOff_IgnoresAnOldKnownFix_AndAsksTheBrowser()
    {
        await _service.OnFixAsync(North111m); // a fix without sharing on
        var result = await _service.GetShareFixAsync();

        Assert.Equal(Home, result.Fix);
        Assert.Equal(1, _js.CurrentPositionCalls);
    }

    [Fact]
    public async Task AShareFix_AsksTheBrowserBeforeAnythingElseIsAwaited()
    {
        // The first thing the call touches is the browser: it is reached synchronously, before the returned task is even awaited.
        var asked = false;
        _js.OnInvoke = id => asked |= id == "relayMessenger.geolocation.getCurrentPosition";

        var task = _service.GetShareFixAsync();

        Assert.True(asked);
        await task;
        _storage.Verify(s => s.GetItemAsync(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData("Location permission denied.", LocationHelp.BlockedText)]
    [InlineData(LocationHelp.PositionUnavailableText, LocationHelp.PositionUnavailableText)]
    [InlineData("Location needs a secure connection (HTTPS or localhost), and this page is not secure.", LocationHelp.InsecureText)]
    [InlineData("This browser has no location support.", LocationHelp.NoSupportText)]
    [InlineData("Timed out waiting for a location fix.", "Timed out waiting for a location fix.")] // anything else as the browser's side says it
    public async Task AShareFix_ThatFails_SaysWhy_AndChangesNothing(string browserSays, string reason)
    {
        _js.FailWith = browserSays;

        var result = await _service.GetShareFixAsync();

        Assert.Null(result.Fix);
        Assert.Equal(reason, result.Reason);
        Assert.False(_service.IsBlocked);
        Assert.Null(_service.LastError);
        Assert.Equal(LocationStatus.Off, _service.Status);
        Assert.False(_service.OptedOut);
        _storage.Verify(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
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
        public int CurrentPositionCalls { get; private set; }
        /// <summary>The watch's error callback as the app registered it.</summary>
        public Action<string>? WatchError { get; private set; }
        /// <summary>When set, getCurrentPosition answers only once this completes.</summary>
        public Task? HoldCurrentPosition { get; set; }

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, CancellationToken.None, args);

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            OnInvoke?.Invoke(identifier);
            if (identifier == "relayMessenger.geolocation.getCurrentPosition") CurrentPositionCalls++;
            if (identifier == "relayMessenger.geolocation.watchPosition")
            {
                if (FailWatch) throw new JSException("watch failed");
                WatchStarted = true;
                if (args is { Length: > 0 } && args[0] is not null)
                    WatchError = msg => InvokeWatchError(args[0]!, msg);
            }
            if (identifier == "relayMessenger.geolocation.getCurrentPosition" && FailWith is not null)
                throw new JSException($"{FailWith}\nError: {FailWith}\n    at http://localhost/js/geolocation.js:54:54"); // as Blazor words a rejected promise
            if (identifier == "relayMessenger.geolocation.getCurrentPosition" && HoldCurrentPosition is { } hold)
                return new ValueTask<T>(hold.ContinueWith(_ => (T)(object)Home, TaskScheduler.Default));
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
