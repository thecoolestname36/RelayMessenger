using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class NotificationServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long NowMs = new DateTimeOffset(Now).ToUnixTimeMilliseconds();

    private sealed class FakeVisibility : IPageVisibility
    {
        public bool IsVisible { get; private set; } = true;
        public event Action<bool>? Changed;
        public int Starts;
        public Task StartAsync() { Starts++; return Task.CompletedTask; }
        public void Set(bool visible) { IsVisible = visible; Changed?.Invoke(visible); }
    }

    private readonly Mock<IMqttService> _mqtt = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private readonly Mock<INotificationInterop> _interop = new();
    private readonly Dictionary<string, string> _store = new();
    private readonly FakeVisibility _visibility = new();
    private readonly AppNavigationState _nav = new();
    private readonly NodeService _nodes = new(NullLogger<NodeService>.Instance);
    private readonly ChannelService _channels;
    private readonly MessageRouterService _router;
    private readonly ConversationService _conversations;
    private readonly NotificationService _svc;
    private readonly MeshChannel _chan = MeshChannel.FromBase64("LongFast", "AQ==");

    // What the fake browser answers, and what it was asked, in order.
    private NotificationEnv _env = new("ok", "default", "desktop");
    private Func<Task<string>> _requestAnswer = () => Task.FromResult("granted");
    private Func<NotificationRequest, Task<string>> _showAnswer = _ => Task.FromResult("shown");
    private readonly List<string> _calls = [];
    private readonly List<NotificationRequest> _shown = [];
    private readonly List<string> _closed = [];
    private int _closeAll;

    public NotificationServiceTests()
    {
        _mqtt.SetupGet(m => m.Region).Returns("US");
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _interop.Setup(i => i.ReadAsync()).Returns(() => { _calls.Add("read"); return Task.FromResult(_env); });
        _interop.Setup(i => i.RequestPermissionAsync()).Returns(() => { _calls.Add("request"); return _requestAnswer(); });
        _interop.Setup(i => i.ShowAsync(It.IsAny<NotificationRequest>())).Returns((NotificationRequest r) => { _calls.Add("show"); _shown.Add(r); return _showAnswer(r); });
        _interop.Setup(i => i.CloseAsync(It.IsAny<string>())).Returns((string t) => { _calls.Add("close"); _closed.Add(t); return Task.CompletedTask; });
        _interop.Setup(i => i.CloseAllAsync()).Returns(() => { _calls.Add("closeAll"); _closeAll++; return Task.CompletedTask; });
        _interop.Setup(i => i.ListenAsync(It.IsAny<Func<string, Task>>())).Returns(() => { _calls.Add("listen"); return Task.CompletedTask; });

        var identity = new MeshIdentityService(_storage.Object, NullLogger<MeshIdentityService>.Instance);
        _channels = TestChannels.WithLongFast(_storage.Object);
        _router = new MessageRouterService(_mqtt.Object, _nodes, identity, _channels, NullLogger<MessageRouterService>.Instance, new OutboundQueue(_mqtt.Object, interval: TimeSpan.Zero));
        _router.InboundSlice = TimeSpan.MaxValue; // handle each raised packet synchronously
        _router.Clock = () => Now; // the relay's clock too: no clock offset on the mocked link
        _conversations = new ConversationService(_router, _channels, _nodes);
        _router.StartAsync().GetAwaiter().GetResult();
        _svc = new NotificationService(_interop.Object, _router, _conversations, _channels, _visibility, _storage.Object, _nav, NullLogger<NotificationService>.Instance);
        _calls.Clear();
    }

    private static ChatMessage ChannelText(string text = "hi", string channel = "LongFast", double ageSeconds = 1, string from = "Ann", bool outgoing = false)
        => new(1, 0xA1, 0xFFFFFFFF, from, text, channel, false, outgoing, Now.AddSeconds(-ageSeconds), NowMs - (long)(ageSeconds * 1000));

    private static ChatMessage Dm(string text = "psst", double ageSeconds = 1, string from = "Bob")
        => new(2, 0xB2, 0xA1, from, text, null, true, false, Now.AddSeconds(-ageSeconds), NowMs - (long)(ageSeconds * 1000));

    /// <summary>Loaded, switched on and allowed, the page hidden: the state in which a live message notifies.</summary>
    private async Task ReadyAsync()
    {
        _env = new NotificationEnv("ok", "default", "desktop");
        await _svc.LoadAsync();
        await _svc.StartAsync();
        _visibility.Set(false);
        _shown.Clear();
        _closed.Clear();
        _calls.Clear();
    }

    private string? Saved => _store.GetValueOrDefault("notify_prefs");

    // ---- Switching on ----

    [Fact]
    public async Task StartAsync_TheRequestIsTheFirstInteropCall()
    {
        await _svc.LoadAsync();
        _calls.Clear();

        await _svc.StartAsync();

        Assert.Equal(["request", "show"], _calls);
    }

    [Fact]
    public async Task StartAsync_AsksBeforeAnythingElseIsAwaited()
    {
        await _svc.LoadAsync();
        _calls.Clear();
        var answer = new TaskCompletionSource<string>();
        _requestAnswer = () => answer.Task;

        var start = _svc.StartAsync();

        // Still waiting for the browser's answer: the request was the only call, made inside the tap.
        Assert.False(start.IsCompleted);
        Assert.Equal(["request"], _calls);
        answer.SetResult("granted");
        await start;
    }

    [Fact]
    public async Task StartAsync_Granted_ShowsTheForcedTestNotification_AndSavesOn()
    {
        await _svc.LoadAsync();

        await _svc.StartAsync();

        var test = Assert.Single(_shown);
        Assert.Equal("relay-test", test.Tag);
        Assert.Equal("Relay Messenger", test.Title);
        Assert.Equal("Notifications are on. You'll get them while the app is running.", test.Body);
        Assert.True(test.Force);
        Assert.True(_svc.IsOn);
        Assert.Equal("granted", _svc.Permission);
        Assert.Equal(NotificationSignal.Working, _svc.Signal);
        Assert.Equal(NotificationHelp.OnNote, _svc.Note);
        Assert.Equal("{\"Enabled\":true,\"ShowText\":true}", Saved);
    }

    [Fact]
    public async Task StartAsync_WhileWaiting_IsOnAndYellow_AndSavesNothing()
    {
        await _svc.LoadAsync();
        var answer = new TaskCompletionSource<string>();
        _requestAnswer = () => answer.Task;
        var changes = 0;
        _svc.OnChanged += () => changes++;

        var start = _svc.StartAsync();

        Assert.True(_svc.IsOn);
        Assert.Equal(NotificationSignal.Looking, _svc.Signal);
        Assert.Equal(NotificationHelp.AskingNote, _svc.Note);
        Assert.Equal("Waiting for permission", _svc.Summary);
        Assert.Equal("bi-bell", NotificationBell.Icon(_svc.Signal, _svc.IsOn, _svc.Availability));
        Assert.True(changes > 0);
        Assert.Null(Saved);
        answer.SetResult("granted");
        await start;
    }

    [Fact]
    public async Task StartAsync_QuestionClosed_IsOffAndRed_WithoutATestNotificationOrASave()
    {
        _requestAnswer = () => Task.FromResult("default");
        await _svc.LoadAsync();

        await _svc.StartAsync();

        Assert.False(_svc.IsOn);
        Assert.Equal(NotificationSignal.Problem, _svc.Signal);
        Assert.Equal(NotificationHelp.ClosedNote, _svc.Note);
        Assert.False(_svc.IsBlocked);
        Assert.False(_svc.ShowBlockedSteps);
        Assert.Equal("bi-bell-slash", NotificationBell.Icon(_svc.Signal, _svc.IsOn, _svc.Availability));
        Assert.Empty(_shown);
        Assert.Null(Saved);
    }

    [Fact]
    public async Task StartAsync_Refused_IsOffAndRed_WithTheStepsShown()
    {
        _requestAnswer = () => Task.FromResult("denied");
        await _svc.LoadAsync();

        await _svc.StartAsync();

        Assert.False(_svc.IsOn);
        Assert.Equal(NotificationSignal.Problem, _svc.Signal);
        Assert.Equal(NotificationHelp.RefusedNote, _svc.Note);
        Assert.True(_svc.IsBlocked);
        Assert.True(_svc.ShowBlockedSteps);
        Assert.Equal("Blocked by the browser", _svc.Summary);
        Assert.Empty(_shown);
        Assert.Null(Saved);
    }

    [Fact]
    public async Task StartAsync_RetryFromBlocked_KeepsTheStepsOnScreen()
    {
        _requestAnswer = () => Task.FromResult("denied");
        await _svc.LoadAsync();
        await _svc.StartAsync();
        var answer = new TaskCompletionSource<string>();
        _requestAnswer = () => answer.Task;

        var retry = _svc.StartAsync();

        // Yellow while it waits, and the steps do not jump away.
        Assert.Equal(NotificationSignal.Looking, _svc.Signal);
        Assert.True(_svc.ShowBlockedSteps);
        answer.SetResult("denied");
        await retry;
        Assert.True(_svc.ShowBlockedSteps);
    }

    [Fact]
    public async Task StartAsync_RetryFromBlocked_KeepsTheStepsUntilTheTestNotificationIsOut()
    {
        _requestAnswer = () => Task.FromResult("denied");
        await _svc.LoadAsync();
        await _svc.StartAsync();
        _requestAnswer = () => Task.FromResult("granted");
        var shown = new TaskCompletionSource<string>();
        _showAnswer = _ => shown.Task;

        var retry = _svc.StartAsync();

        // Allowed now, but the test notification is still on its way: the page must not jump yet.
        Assert.Equal("granted", _svc.Permission);
        Assert.False(_svc.IsBlocked);
        Assert.True(_svc.ShowBlockedSteps);
        shown.SetResult("shown");
        await retry;
        Assert.False(_svc.ShowBlockedSteps);
    }

    [Fact]
    public async Task StartAsync_RetryFromClosed_NeverShowsTheSteps()
    {
        _requestAnswer = () => Task.FromResult("default");
        await _svc.LoadAsync();
        await _svc.StartAsync();
        var answer = new TaskCompletionSource<string>();
        _requestAnswer = () => answer.Task;

        var retry = _svc.StartAsync();

        Assert.False(_svc.ShowBlockedSteps);
        answer.SetResult("granted");
        await retry;
    }

    [Theory]
    [InlineData("no-worker", "the app's background worker isn't running. Reload the page and try again.")]
    [InlineData("error:timed out after 5 s", "timed out after 5 s")]
    public async Task StartAsync_ShowFailed_IsOffAndRed_WithTheReason_AndNotSaved(string result, string reason)
    {
        _showAnswer = _ => Task.FromResult(result);
        await _svc.LoadAsync();

        await _svc.StartAsync();

        Assert.False(_svc.IsOn);
        Assert.Equal(NotificationSignal.Problem, _svc.Signal);
        Assert.Equal(reason, _svc.LastError);
        Assert.Equal($"Couldn't show a notification: {reason}", _svc.Note);
        Assert.Equal("granted", _svc.Permission);
        Assert.Null(Saved);
    }

    [Fact]
    public async Task StartAsync_TheInteropThrowing_IsTheSameRedError_AndNeverThrows()
    {
        _requestAnswer = () => throw new InvalidOperationException("no prompt here");
        await _svc.LoadAsync();

        await _svc.StartAsync();

        Assert.False(_svc.IsOn);
        Assert.Equal("no prompt here", _svc.LastError);
        Assert.Equal(NotificationSignal.Problem, _svc.Signal);
        Assert.Null(Saved);
    }

    [Fact]
    public async Task StartAsync_AfterAFailure_ATryAnewClearsTheError()
    {
        _showAnswer = _ => Task.FromResult("no-worker");
        await _svc.LoadAsync();
        await _svc.StartAsync();
        Assert.NotNull(_svc.LastError);
        _showAnswer = _ => Task.FromResult("shown");

        await _svc.StartAsync();

        Assert.Null(_svc.LastError);
        Assert.True(_svc.IsOn);
        Assert.Equal(NotificationSignal.Working, _svc.Signal);
    }

    [Fact]
    public async Task StartAsync_SwitchedOffWhileWaiting_StaysOff()
    {
        await _svc.LoadAsync();
        var answer = new TaskCompletionSource<string>();
        _requestAnswer = () => answer.Task;
        var start = _svc.StartAsync();

        await _svc.StopAsync();
        answer.SetResult("granted");
        await start;

        Assert.False(_svc.IsOn);
        Assert.Empty(_shown);
        Assert.Equal("{\"Enabled\":false,\"ShowText\":true}", Saved);
    }

    [Theory]
    [InlineData("none", NotificationAvailability.NoSupport)]
    [InlineData("insecure", NotificationAvailability.Insecure)]
    [InlineData("ios-browser", NotificationAvailability.IosBrowser)]
    public async Task StartAsync_WhereNotificationsCannotBeOffered_DoesNothing(string support, NotificationAvailability availability)
    {
        _env = new NotificationEnv(support, "default", "ios");
        await _svc.LoadAsync();
        _calls.Clear();

        await _svc.StartAsync();

        Assert.Equal(availability, _svc.Availability);
        Assert.False(_svc.IsOn);
        Assert.Empty(_calls);
    }

    // ---- Loading ----

    [Fact]
    public async Task LoadAsync_NeverPromptsAndNeverShows_EvenWhenSavedOn()
    {
        _store["notify_prefs"] = "{\"Enabled\":true,\"ShowText\":true}";
        _env = new NotificationEnv("ok", "granted", "android");

        await _svc.LoadAsync();

        _interop.Verify(i => i.RequestPermissionAsync(), Times.Never);
        _interop.Verify(i => i.ShowAsync(It.IsAny<NotificationRequest>()), Times.Never);
        Assert.True(_svc.IsLoaded);
        Assert.True(_svc.IsOn);
        Assert.Equal(NotificationSignal.Working, _svc.Signal);
        Assert.Equal("android", _svc.Device);
        Assert.Equal(1, _visibility.Starts);
    }

    [Fact]
    public async Task LoadAsync_RunsOnce()
    {
        await _svc.LoadAsync();
        await _svc.LoadAsync();

        Assert.Equal(["read"], _calls);
    }

    [Fact]
    public async Task LoadAsync_NeverTried_IsGreyAndOff()
    {
        await _svc.LoadAsync();

        Assert.False(_svc.IsOn);
        Assert.Equal(NotificationSignal.Off, _svc.Signal);
        Assert.Equal(NotificationHelp.NeverTriedNote, _svc.Note);
        Assert.Equal("Off", _svc.Summary);
        Assert.False(_svc.ShowBlockedSteps);
        Assert.Equal("bi-bell-slash", NotificationBell.Icon(_svc.Signal, _svc.IsOn, _svc.Availability));
        Assert.Equal("idle", NotificationBell.CssClass(_svc.Signal));
    }

    [Fact]
    public async Task LoadAsync_WasOnNowDenied_IsOnAndRed_WithTheSteps()
    {
        _store["notify_prefs"] = "{\"Enabled\":true,\"ShowText\":true}";
        _env = new NotificationEnv("ok", "denied", "desktop");

        await _svc.LoadAsync();

        Assert.True(_svc.IsOn);
        Assert.Equal(NotificationSignal.Problem, _svc.Signal);
        Assert.Equal(NotificationHelp.NowBlockedNote, _svc.Note);
        Assert.True(_svc.IsBlocked);
        Assert.True(_svc.ShowBlockedSteps);
        Assert.Equal("Blocked by the browser", _svc.Summary);
        Assert.Equal("bi-bell-fill", NotificationBell.Icon(_svc.Signal, _svc.IsOn, _svc.Availability));
    }

    [Fact]
    public async Task LoadAsync_WasOnNowDefault_IsOnAndRed_WithoutSteps()
    {
        _store["notify_prefs"] = "{\"Enabled\":true,\"ShowText\":true}";
        _env = new NotificationEnv("ok", "default", "desktop");

        await _svc.LoadAsync();

        Assert.True(_svc.IsOn);
        Assert.Equal(NotificationSignal.Problem, _svc.Signal);
        Assert.Equal(NotificationHelp.NowAskNote, _svc.Note);
        Assert.False(_svc.ShowBlockedSteps);
        Assert.Equal("Needs permission again", _svc.Summary);
    }

    [Theory]
    [InlineData("none", NotificationAvailability.NoSupport)]
    [InlineData("insecure", NotificationAvailability.Insecure)]
    [InlineData("ios-browser", NotificationAvailability.IosBrowser)]
    public async Task LoadAsync_Unavailable_IsGreyAndDisabled_WithItsText(string support, NotificationAvailability availability)
    {
        _store["notify_prefs"] = "{\"Enabled\":true,\"ShowText\":true}";
        _env = new NotificationEnv(support, "granted", "ios");

        await _svc.LoadAsync();

        Assert.Equal(availability, _svc.Availability);
        Assert.False(_svc.IsOn);
        Assert.Equal(NotificationSignal.Off, _svc.Signal);
        Assert.Equal("Not available here", _svc.Summary);
        Assert.NotEmpty(_svc.UnavailableText);
        Assert.Equal("bi-bell-slash", NotificationBell.Icon(_svc.Signal, _svc.IsOn, _svc.Availability));
    }

    [Fact]
    public async Task LoadAsync_UnreadablePrefs_MeanTheDefaults()
    {
        _store["notify_prefs"] = "not json {";

        await _svc.LoadAsync();

        Assert.False(_svc.IsOn);
        Assert.True(_svc.ShowText);
        Assert.True(_svc.IsLoaded);
    }

    [Fact]
    public async Task LoadAsync_SavedShowTextOff_IsKept()
    {
        _store["notify_prefs"] = "{\"Enabled\":false,\"ShowText\":false}";

        await _svc.LoadAsync();

        Assert.False(_svc.ShowText);
    }

    [Fact]
    public async Task LoadAsync_AnInteropThatCannotBeRead_StillLoads()
    {
        _interop.Setup(i => i.ReadAsync()).ThrowsAsync(new InvalidOperationException("nope"));

        await _svc.LoadAsync();

        Assert.True(_svc.IsLoaded);
        Assert.False(_svc.IsOn);
    }

    [Fact]
    public async Task LoadAsync_RaisesChanged()
    {
        var changes = 0;
        _svc.OnChanged += () => changes++;

        await _svc.LoadAsync();

        Assert.True(changes > 0);
    }

    // ---- Switching off, show text, permission ----

    [Fact]
    public async Task StopAsync_SavesOff_AndClosesEverything()
    {
        await ReadyAsync();
        await _svc.OnIncomingAsync(ChannelText());

        await _svc.StopAsync();

        Assert.False(_svc.IsOn);
        Assert.Equal(NotificationSignal.Off, _svc.Signal);
        Assert.Equal("{\"Enabled\":false,\"ShowText\":true}", Saved);
        Assert.Equal(1, _closeAll);
        // Off means no more notifications.
        _shown.Clear();
        await _svc.OnIncomingAsync(ChannelText("again"));
        Assert.Empty(_shown);
    }

    [Fact]
    public async Task StopAsync_AfterARefusal_ClearsTheErrorAndIsGreyAgain()
    {
        _showAnswer = _ => Task.FromResult("no-worker");
        await _svc.LoadAsync();
        await _svc.StartAsync();

        await _svc.StopAsync();

        Assert.Null(_svc.LastError);
        Assert.Equal(NotificationSignal.Off, _svc.Signal);
    }

    [Fact]
    public async Task SetShowTextAsync_ActsAtOnce_AndIsSaved_KeepingTheSwitch()
    {
        await _svc.LoadAsync();
        await _svc.StartAsync();

        await _svc.SetShowTextAsync(false);

        Assert.False(_svc.ShowText);
        Assert.Equal("{\"Enabled\":true,\"ShowText\":false}", Saved);
    }

    [Fact]
    public async Task SetShowTextAsync_WhileOff_DoesNotSaveTheSwitchOn()
    {
        await _svc.LoadAsync();

        await _svc.SetShowTextAsync(false);

        Assert.Equal("{\"Enabled\":false,\"ShowText\":false}", Saved);
    }

    [Fact]
    public async Task RefreshPermissionAsync_FollowsTheBrowser_AndRaisesOnlyOnAChange()
    {
        _store["notify_prefs"] = "{\"Enabled\":true,\"ShowText\":true}";
        _env = new NotificationEnv("ok", "granted", "desktop");
        await _svc.LoadAsync();
        var changes = 0;
        _svc.OnChanged += () => changes++;

        await _svc.RefreshPermissionAsync();
        Assert.Equal(0, changes);

        _env = new NotificationEnv("ok", "denied", "desktop");
        await _svc.RefreshPermissionAsync();

        Assert.Equal(1, changes);
        Assert.Equal("denied", _svc.Permission);
        Assert.Equal(NotificationSignal.Problem, _svc.Signal);
        _interop.Verify(i => i.RequestPermissionAsync(), Times.Never); // reading never asks
    }

    [Fact]
    public async Task RefreshPermissionAsync_AllowedAgainInTheBrowser_TurnsTheOnSwitchGreen()
    {
        _store["notify_prefs"] = "{\"Enabled\":true,\"ShowText\":true}";
        _env = new NotificationEnv("ok", "denied", "desktop");
        await _svc.LoadAsync();
        Assert.Equal(NotificationSignal.Problem, _svc.Signal);

        _env = new NotificationEnv("ok", "granted", "desktop");
        await _svc.RefreshPermissionAsync();

        Assert.Equal(NotificationSignal.Working, _svc.Signal);
    }

    [Fact]
    public async Task RefreshPermissionAsync_WhileTheQuestionIsOpen_ChangesNothing()
    {
        await _svc.LoadAsync();
        var answer = new TaskCompletionSource<string>();
        _requestAnswer = () => answer.Task;
        var start = _svc.StartAsync();
        _env = new NotificationEnv("ok", "denied", "desktop");

        await _svc.RefreshPermissionAsync();

        Assert.Equal("default", _svc.Permission);
        answer.SetResult("granted");
        await start;
    }

    // ---- Which messages notify ----

    [Fact]
    public async Task ALiveChannelText_WhileHidden_Notifies()
    {
        await ReadyAsync();

        await _svc.OnIncomingAsync(ChannelText("hello"));

        var n = Assert.Single(_shown);
        Assert.Equal("c:LongFast", n.Tag);
        Assert.Equal("c:LongFast", n.Conversation);
        Assert.Equal("LongFast", n.Title);
        Assert.Equal("Ann: hello", n.Body);
        Assert.False(n.Force);
    }

    [Fact]
    public async Task ALiveDm_WhileHidden_Notifies()
    {
        await ReadyAsync();

        await _svc.OnIncomingAsync(Dm("psst"));

        var n = Assert.Single(_shown);
        Assert.Equal("d:178", n.Tag); // !000000b2 is node 178
        Assert.Equal("d:178", n.Conversation);
        Assert.Equal("Bob", n.Title);
        Assert.Equal("psst", n.Body);
    }

    [Fact]
    public async Task APageInFront_NeverNotifies()
    {
        await ReadyAsync();
        _visibility.Set(true);

        await _svc.OnIncomingAsync(ChannelText());
        await _svc.OnIncomingAsync(Dm());

        Assert.Empty(_shown);
    }

    [Fact]
    public async Task WithTheSwitchOff_NothingNotifies()
    {
        await _svc.LoadAsync();
        _visibility.Set(false);

        await _svc.OnIncomingAsync(ChannelText());

        Assert.Empty(_shown);
    }

    [Fact]
    public async Task WithoutPermission_NothingNotifies()
    {
        _store["notify_prefs"] = "{\"Enabled\":true,\"ShowText\":true}";
        _env = new NotificationEnv("ok", "denied", "desktop");
        await _svc.LoadAsync();
        _visibility.Set(false);

        await _svc.OnIncomingAsync(ChannelText());

        Assert.Empty(_shown);
    }

    [Fact]
    public async Task AChannelWithItsSwitchOff_DoesNotNotify_ButADmStill_Does()
    {
        await ReadyAsync();
        await _channels.SaveAsync([_channels.Configs[0] with { Notify = false }]);

        await _svc.OnIncomingAsync(ChannelText());
        Assert.Empty(_shown);

        await _svc.OnIncomingAsync(Dm());
        Assert.Single(_shown);
    }

    [Fact]
    public async Task AChannelWeNoLongerHave_DoesNotNotify()
    {
        await ReadyAsync();

        await _svc.OnIncomingAsync(ChannelText(channel: "Gone"));

        Assert.Empty(_shown);
    }

    [Fact]
    public async Task OurOwnMessage_NeverNotifies()
    {
        await ReadyAsync();

        await _svc.OnIncomingAsync(ChannelText(outgoing: true));

        Assert.Empty(_shown);
    }

    [Fact]
    public async Task AMessageOlderThanFiveMinutesOnTheRelay_NeverNotifies()
    {
        await ReadyAsync();

        await _svc.OnIncomingAsync(ChannelText(ageSeconds: 301));
        await _svc.OnIncomingAsync(Dm(ageSeconds: 3600));

        Assert.Empty(_shown);
    }

    [Fact]
    public async Task AMessageJustUnderFiveMinutesOld_StillNotifies()
    {
        await ReadyAsync();

        await _svc.OnIncomingAsync(ChannelText(ageSeconds: 299));

        Assert.Single(_shown);
    }

    [Fact]
    public async Task TheAgeIsReadOnTheRelaysClock_NotTheBrowsers()
    {
        await ReadyAsync();
        // The relay's clock is ten minutes ahead of ours: a message that is 1 s old by our clock is old on the relay.
        _mqtt.SetupGet(m => m.RelayClockOffset).Returns(TimeSpan.FromMinutes(10));

        await _svc.OnIncomingAsync(ChannelText(ageSeconds: 1));

        Assert.Empty(_shown);
    }

    [Fact]
    public async Task AMessageWithoutARelayTime_UsesItsOwnTimestamp()
    {
        await ReadyAsync();

        await _svc.OnIncomingAsync(ChannelText() with { RelayMs = null, TimestampUtc = Now.AddSeconds(-10) });
        Assert.Single(_shown);

        await _svc.OnIncomingAsync(ChannelText() with { RelayMs = null, TimestampUtc = Now.AddMinutes(-6) });
        Assert.Single(_shown);
    }

    [Fact]
    public async Task AShowThatFails_IsSwallowed_AndLeavesNothingToClose()
    {
        await ReadyAsync();
        _showAnswer = _ => throw new InvalidOperationException("worker gone");

        await _svc.OnIncomingAsync(ChannelText());
        _visibility.Set(true);
        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));

        Assert.Empty(_closed);
    }

    [Fact]
    public async Task ASwitchTurnedOffWhileANotificationIsBeingShown_ClosesItAgain()
    {
        await ReadyAsync();
        var shown = new TaskCompletionSource<string>();
        _showAnswer = _ => shown.Task;

        var incoming = _svc.OnIncomingAsync(ChannelText());
        await _svc.StopAsync();
        shown.SetResult("shown");
        await incoming;

        Assert.Equal(["c:LongFast"], _closed);
    }

    [Fact]
    public async Task ARefusedShow_IsNotRemembered()
    {
        await ReadyAsync();
        _showAnswer = _ => Task.FromResult("visible");
        await _svc.OnIncomingAsync(ChannelText());
        _visibility.Set(true);

        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));

        Assert.Empty(_closed);
    }

    [Fact]
    public async Task ThroughTheRouter_ALiveTextNotifies_AndHistoryDoesNot()
    {
        await ReadyAsync();
        _router.Clock = () => DateTime.UtcNow; // real time for packets built now
        var other = MeshPacketCodecTests.NewIdentity();
        var live = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("live one"));
        var old = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("from history"));

        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(old.Topic, old.Payload, DateTime.UtcNow, true));
        Assert.Empty(_shown);

        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(live.Topic, live.Payload, null!, false));

        var n = Assert.Single(_shown);
        Assert.Equal("c:LongFast", n.Tag);
        Assert.EndsWith(": live one", n.Body);
    }

    [Fact]
    public async Task LoadingTwice_StillGivesOneNotificationPerMessage()
    {
        await _svc.LoadAsync();
        await _svc.LoadAsync();
        await _svc.StartAsync();
        _visibility.Set(false);
        _shown.Clear();
        _router.Clock = () => DateTime.UtcNow;
        var other = MeshPacketCodecTests.NewIdentity();
        var live = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("once"));

        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(live.Topic, live.Payload, null!, false));

        Assert.Single(_shown);
    }

    [Fact]
    public async Task AfterDispose_TheRouterIsNotListenedTo()
    {
        await ReadyAsync();
        _svc.Dispose();
        _router.Clock = () => DateTime.UtcNow;
        var other = MeshPacketCodecTests.NewIdentity();
        var live = MeshPacketCodec.BuildChannelPacket("US", other, _chan, MeshPacketCodec.TextData("nobody listens"));

        _mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(live.Topic, live.Payload, null!, false));

        Assert.Empty(_shown);
    }

    // ---- Wording ----

    [Fact]
    public async Task WithShowTextOff_TheBodyNamesOnlyTheSender()
    {
        await ReadyAsync();
        await _svc.SetShowTextAsync(false);

        await _svc.OnIncomingAsync(ChannelText("a secret"));
        await _svc.OnIncomingAsync(Dm("another secret"));

        Assert.Equal(["New message from Ann", "New message from Bob"], _shown.Select(n => n.Body));
        Assert.All(_shown, n => Assert.DoesNotContain("secret", n.Body));
    }

    [Fact]
    public async Task ALongTextIsCutTo140Characters()
    {
        await ReadyAsync();

        await _svc.OnIncomingAsync(Dm(new string('x', 500)));

        Assert.Equal(140, Assert.Single(_shown).Body.Length);
    }

    // ---- One tag per conversation ----

    [Fact]
    public async Task EveryMessageOfAConversation_UsesTheSameTag_SoItReplacesTheLast()
    {
        await ReadyAsync();

        await _svc.OnIncomingAsync(ChannelText("one"));
        await _svc.OnIncomingAsync(ChannelText("two"));
        await _svc.OnIncomingAsync(Dm("three"));

        Assert.Equal(["c:LongFast", "c:LongFast", "d:178"], _shown.Select(n => n.Tag));
        // Only one tag per conversation is kept to close: reading closes it once.
        _visibility.Set(true);
        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));
        Assert.Equal(["c:LongFast"], _closed);
    }

    // ---- Clearing ----

    [Fact]
    public async Task Reading_WhileThePageIsInFront_ClosesTheConversationsNotification()
    {
        await ReadyAsync();
        await _svc.OnIncomingAsync(ChannelText());
        await _svc.OnIncomingAsync(Dm());
        _visibility.Set(true);
        _closed.Clear();

        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));

        Assert.Equal(["c:LongFast"], _closed);
    }

    [Fact]
    public async Task Reading_WhileThePageIsHidden_ClosesNothing()
    {
        await ReadyAsync();
        await _svc.OnIncomingAsync(ChannelText());

        // An open thread syncs its read marker even while the page is hidden: nobody has seen the message.
        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));

        Assert.Empty(_closed);
    }

    [Fact]
    public async Task Reading_AConversationWithoutANotification_ClosesNothing()
    {
        await ReadyAsync();
        _visibility.Set(true);

        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));

        Assert.Empty(_closed);
    }

    [Fact]
    public async Task ANotificationIsClosedOnlyOnce()
    {
        await ReadyAsync();
        await _svc.OnIncomingAsync(ChannelText());
        _visibility.Set(true);

        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));
        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));

        Assert.Single(_closed);
    }

    [Fact]
    public async Task BecomingVisible_ClosesTheOpenThreadsNotification_WhileItIsOnScreen()
    {
        await ReadyAsync();
        _nav.OpenConversation(ConversationKey.ForChannel("LongFast"));
        await _svc.OnIncomingAsync(ChannelText());
        await _svc.OnIncomingAsync(Dm());

        _visibility.Set(true);

        Assert.Equal(["c:LongFast"], _closed);
    }

    [Fact]
    public async Task BecomingVisible_ClosesNothing_WhileAnotherTabIsShown()
    {
        await ReadyAsync();
        _nav.OpenConversation(ConversationKey.ForChannel("LongFast"));
        _nav.Navigate(AppView.Settings); // OpenThread stays set under another tab
        await _svc.OnIncomingAsync(ChannelText());

        _visibility.Set(true);

        Assert.Empty(_closed);
    }

    [Fact]
    public async Task BecomingVisible_OnTheMapWithTheChatDocked_ClosesTheOpenThreadsNotification()
    {
        await ReadyAsync();
        _nav.SetMapChatDocked(true);
        _nav.OpenConversation(ConversationKey.ForChannel("LongFast"));
        _nav.Navigate(AppView.Map);
        await _svc.OnIncomingAsync(ChannelText());

        _visibility.Set(true);

        Assert.Equal(["c:LongFast"], _closed);
    }

    [Fact]
    public async Task BecomingVisible_OnTheMapWithoutTheChat_ClosesNothing()
    {
        await ReadyAsync();
        _nav.OpenConversation(ConversationKey.ForChannel("LongFast"));
        _nav.Navigate(AppView.Map);
        await _svc.OnIncomingAsync(ChannelText());

        _visibility.Set(true);

        Assert.Empty(_closed);
    }

    [Fact]
    public async Task BecomingVisible_WithoutAnOpenThread_ClosesNothing()
    {
        await ReadyAsync();
        await _svc.OnIncomingAsync(ChannelText());

        _visibility.Set(true);

        Assert.Empty(_closed);
    }

    [Fact]
    public async Task BecomingHidden_ClosesNothing()
    {
        await ReadyAsync();
        _nav.OpenConversation(ConversationKey.ForChannel("LongFast"));
        await _svc.OnIncomingAsync(ChannelText());

        _visibility.Set(false); // hidden again: the open thread's notification is not seen

        Assert.Empty(_closed);
    }

    [Fact]
    public async Task ADeletedConversation_ClosesItsNotification()
    {
        await ReadyAsync();
        await _svc.OnIncomingAsync(Dm());
        await _svc.OnIncomingAsync(ChannelText());

        _conversations.DeleteConversations([ConversationKey.ForDirect(0xB2)]);

        Assert.Equal(["d:178"], _closed);
    }

    [Fact]
    public async Task ARemovedChannel_ClosesItsNotification_EvenWhileHidden()
    {
        await ReadyAsync();
        await _channels.SaveAsync([_channels.Configs[0], new ChannelConfig("Other", ChannelService.DefaultPsk)]);
        await _svc.OnIncomingAsync(ChannelText(channel: "Other"));
        await _channels.SaveAsync([_channels.Configs[0]]);

        _conversations.ForgetChannel("Other");

        Assert.Equal(["c:Other"], _closed);
    }

    [Fact]
    public async Task DeleteAll_ClosesEveryNotification()
    {
        await ReadyAsync();
        await _svc.OnIncomingAsync(ChannelText());
        await _svc.OnIncomingAsync(Dm());

        await _conversations.DeleteAllAsync();

        Assert.Equal(1, _closeAll);
        // Nothing is left to close one by one.
        _visibility.Set(true);
        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));
        Assert.Empty(_closed);
    }

    [Fact]
    public async Task ASwitchedOffService_IgnoresWhatItNeverShowed()
    {
        await _svc.LoadAsync();
        _visibility.Set(true);

        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));
        _conversations.DeleteConversations([ConversationKey.ForDirect(0xB2)]);

        Assert.Empty(_closed);
    }

    [Fact]
    public async Task ACloseThatThrows_IsSwallowed()
    {
        await ReadyAsync();
        await _svc.OnIncomingAsync(ChannelText());
        _interop.Setup(i => i.CloseAsync(It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("worker gone"));
        _visibility.Set(true);

        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));
        await Task.Yield();
    }

    // ---- A tap on a notification ----

    [Fact]
    public async Task OnOpenedAsync_OpensTheChannelsThread()
    {
        await _svc.LoadAsync();

        await _svc.OnOpenedAsync("c:LongFast");

        Assert.Equal(ConversationKey.ForChannel("LongFast"), _nav.OpenThread);
        Assert.Equal(AppView.Conversations, _nav.CurrentView);
    }

    [Fact]
    public async Task OnOpenedAsync_OpensADmThread()
    {
        _nav.Navigate(AppView.Map);

        await _svc.OnOpenedAsync("d:178");

        Assert.Equal(ConversationKey.ForDirect(178), _nav.OpenThread);
        Assert.Equal(AppView.Conversations, _nav.CurrentView);
    }

    [Theory]
    [InlineData("c:NoSuchChannel")]
    [InlineData("relay-test")]
    [InlineData("d:notanumber")]
    [InlineData("")]
    public async Task OnOpenedAsync_AnUnknownConversation_OpensNothing(string id)
    {
        await _svc.OnOpenedAsync(id);

        Assert.Null(_nav.OpenThread);
        Assert.Equal(AppView.Conversations, _nav.CurrentView);
    }

    [Fact]
    public async Task OnOpenedAsync_ForgetsTheTag_SoItIsNotClosedAgain()
    {
        await ReadyAsync();
        await _svc.OnIncomingAsync(ChannelText());

        await _svc.OnOpenedAsync("c:LongFast"); // the worker closed that notification itself
        _visibility.Set(true);
        _conversations.MarkRead(ConversationKey.ForChannel("LongFast"));

        Assert.Empty(_closed);
    }

    // ---- Radio safety: this feature never publishes ----

    [Fact]
    public async Task NothingIsEverPublished()
    {
        await ReadyAsync();
        await _svc.OnIncomingAsync(ChannelText());
        await _svc.StopAsync();

        _mqtt.Verify(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
